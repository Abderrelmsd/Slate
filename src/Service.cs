using System.Xml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Bedrock;
using Mesh;
using Signal;

namespace Slate;

public sealed class SlateOptions
{
    public const string SectionName = "Slate";
    /// <summary>How long before the start to remind (each is sent once). Empty disables reminders.</summary>
    public List<TimeSpan> ReminderOffsets { get; set; } = [TimeSpan.FromHours(24), TimeSpan.FromHours(1)];
    /// <summary>The Signal template used for reminders. Data: bookingId, resourceName, start, end, startLocal, endLocal, timeZone, hoursBefore.</summary>
    public string ReminderTemplateKey { get; set; } = "booking-reminder";
    public TimeSpan MaxSlotRange { get; set; } = TimeSpan.FromDays(62);
    /// <summary>Optimistic-lock retries when several callers change one resource at once (each round lets at least one succeed).</summary>
    public int MaxRetries { get; set; } = 40;
}

internal sealed class SlateOptionsValidator : IValidateOptions<SlateOptions>
{
    public ValidateOptionsResult Validate(string? name, SlateOptions o)
    {
        var errors = new List<string>();
        if (o.ReminderOffsets.Any(x => x <= TimeSpan.Zero)) errors.Add("ReminderOffsets must be positive.");
        if (o.ReminderOffsets.Count > 0 && string.IsNullOrWhiteSpace(o.ReminderTemplateKey)) errors.Add("ReminderTemplateKey is required when reminders are enabled.");
        if (o.MaxSlotRange <= TimeSpan.Zero) errors.Add("MaxSlotRange must be positive.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

/// <summary>Resources, availability, slots and bookings. Acts on the ambient Bedrock tenant.</summary>
public interface ISlate
{
    Task<Resource> CreateResourceAsync(ResourceSpec spec, CancellationToken cancellationToken = default);
    Task<Resource> UpdateResourceAsync(Guid id, ResourceSpec spec, bool? active = null, CancellationToken cancellationToken = default);
    Task<Resource> GetResourceAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Resource>> ListResourcesAsync(ResourceKind? kind = null, bool activeOnly = false, CancellationToken cancellationToken = default);
    /// <summary>Hard-deletes the resource and its booking history; refused while it has active future bookings.</summary>
    Task DeleteResourceAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Replaces the weekly rules.</summary>
    Task<Resource> SetAvailabilityAsync(Guid resourceId, IReadOnlyList<AvailabilityRule> rules, CancellationToken cancellationToken = default);
    Task<Resource> AddExceptionAsync(Guid resourceId, AvailabilityException exception, CancellationToken cancellationToken = default);
    Task<Resource> RemoveExceptionAsync(Guid resourceId, Guid exceptionId, CancellationToken cancellationToken = default);

    /// <summary>Free slots of the given length in [from, to): inside availability, outside exceptions, with room under the resource's capacity and buffers, respecting notice/advance limits.</summary>
    Task<IReadOnlyList<Slot>> GetSlotsAsync(Guid resourceId, DateTimeOffset from, DateTimeOffset to, TimeSpan? duration = null, CancellationToken cancellationToken = default);

    Task<Booking> BookAsync(BookingRequest request, CancellationToken cancellationToken = default);
    Task<Booking> ConfirmAsync(Guid bookingId, CancellationToken cancellationToken = default);
    Task<CancellationResult> CancelAsync(Guid bookingId, CancelOptions? options = null, CancellationToken cancellationToken = default);
    Task<Booking> RescheduleAsync(Guid bookingId, DateTimeOffset newStart, bool byStaff = false, CancellationToken cancellationToken = default);
    Task<Booking> MarkNoShowAsync(Guid bookingId, CancellationToken cancellationToken = default);
    Task<Booking> CompleteAsync(Guid bookingId, CancellationToken cancellationToken = default);
    Task<Booking> GetBookingAsync(Guid bookingId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Booking>> ListBookingsAsync(BookingQuery? query = null, CancellationToken cancellationToken = default);
}

internal sealed class SlateService(ISlateStore store, ITenantContextAccessor tenants, IEnumerable<ICancellationPolicy> cancellationPolicies, IEnumerable<INoShowPolicy> noShowPolicies,
    IServiceProvider sp, IOptions<SlateOptions> options, TimeProvider time, ILogger<SlateService> logger) : ISlate
{
    private readonly SlateOptions _o = options.Value;
    private readonly Dictionary<string, ICancellationPolicy> _cancel = cancellationPolicies.ToDictionary(p => p.Name, StringComparer.Ordinal);
    private readonly Dictionary<string, INoShowPolicy> _noShow = noShowPolicies.ToDictionary(p => p.Name, StringComparer.Ordinal);

    // ---- resources ----------------------------------------------------------------------------------------------

    private static void Apply(Resource r, ResourceSpec s)
    {
        if (string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 200) throw new SlateException("A resource name is required (max 200 characters).");
        if (s.Capacity is < 1 or > 10_000) throw new SlateException("Capacity must be 1-10000.");
        if (s.SlotDuration < TimeSpan.FromMinutes(1) || s.MaxDuration < s.SlotDuration) throw new SlateException("SlotDuration must be at least a minute and no longer than MaxDuration.");
        if (s.BufferBefore < TimeSpan.Zero || s.BufferAfter < TimeSpan.Zero || s.MinNotice < TimeSpan.Zero || s.MaxAdvance is { } a && a <= TimeSpan.Zero) throw new SlateException("Buffers, notice and advance limits can't be negative.");
        try { TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId); } catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { throw new SlateException($"Unknown time zone '{s.TimeZoneId}'."); }
        (r.Name, r.Kind, r.TimeZoneId, r.Capacity, r.SlotDuration, r.BufferBefore, r.BufferAfter, r.MinNotice, r.MaxAdvance, r.MaxDuration, r.PolicyName) =
            (s.Name.Trim(), s.Kind, s.TimeZoneId, s.Capacity, s.SlotDuration, s.BufferBefore, s.BufferAfter, s.MinNotice, s.MaxAdvance, s.MaxDuration, s.PolicyName);
    }

    public async Task<Resource> CreateResourceAsync(ResourceSpec spec, CancellationToken ct = default)
    {
        var r = new Resource { Id = Guid.NewGuid(), TenantId = tenants.RequireTenantId() };
        Apply(r, spec);
        await store.AddResourceAsync(r, ct);
        return r;
    }

    private async Task<Resource> MutateResourceAsync(Guid id, Action<Resource> change, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var r = await store.GetResourceAsync(id, ct) ?? throw new ResourceNotFoundException(id);
            change(r);
            try { await store.SaveResourceAsync(r, ct); return r; }
            catch (SlateConflictException) when (attempt < _o.MaxRetries) { }
        }
    }

    public Task<Resource> UpdateResourceAsync(Guid id, ResourceSpec spec, bool? active = null, CancellationToken ct = default)
        => MutateResourceAsync(id, r => { Apply(r, spec); if (active is { } a) r.Active = a; }, ct);

    public async Task<Resource> GetResourceAsync(Guid id, CancellationToken ct = default) { tenants.RequireTenantId(); return await store.GetResourceAsync(id, ct) ?? throw new ResourceNotFoundException(id); }
    public Task<IReadOnlyList<Resource>> ListResourcesAsync(ResourceKind? kind = null, bool activeOnly = false, CancellationToken ct = default) { tenants.RequireTenantId(); return store.ListResourcesAsync(kind, activeOnly, ct); }

    public async Task DeleteResourceAsync(Guid id, CancellationToken ct = default)
    {
        _ = await GetResourceAsync(id, ct);
        if ((await store.ListForResourceAsync(id, time.GetUtcNow(), DateTimeOffset.MaxValue, activeOnly: true, ct)).Count > 0)
            throw new SlateException("The resource has active future bookings; cancel or move them first.");
        await store.DeleteResourceAsync(id, ct);
    }

    // ---- availability -------------------------------------------------------------------------------------------

    public Task<Resource> SetAvailabilityAsync(Guid resourceId, IReadOnlyList<AvailabilityRule> rules, CancellationToken ct = default)
    {
        foreach (var r in rules)
        {
            if (r.Days.Count == 0) throw new SlateException("A rule needs at least one weekday.");
            if (r.End <= r.Start) throw new SlateException("A rule's end must be after its start (split overnight hours into two rules).");
            if (r.ValidFrom is { } f && r.ValidTo is { } t && t < f) throw new SlateException("A rule's ValidTo is before its ValidFrom.");
        }
        return MutateResourceAsync(resourceId, res => res.Rules = [.. rules.Select(x => x.Id == Guid.Empty ? x with { Id = Guid.NewGuid() } : x)], ct);
    }

    public Task<Resource> AddExceptionAsync(Guid resourceId, AvailabilityException e, CancellationToken ct = default)
    {
        if (e.ToDate < e.FromDate) throw new SlateException("An exception's ToDate is before its FromDate.");
        if (e.Start is { } s && e.End is { } en && en <= s) throw new SlateException("An exception's end must be after its start.");
        if ((e.Start is null) != (e.End is null)) throw new SlateException("Give both a start and an end time, or neither for a whole-day exception.");
        return MutateResourceAsync(resourceId, res => res.Exceptions.Add(e.Id == Guid.Empty ? e with { Id = Guid.NewGuid() } : e), ct);
    }

    public Task<Resource> RemoveExceptionAsync(Guid resourceId, Guid exceptionId, CancellationToken ct = default)
        => MutateResourceAsync(resourceId, res => res.Exceptions.RemoveAll(x => x.Id == exceptionId), ct);

    public async Task<IReadOnlyList<Slot>> GetSlotsAsync(Guid resourceId, DateTimeOffset from, DateTimeOffset to, TimeSpan? duration = null, CancellationToken ct = default)
    {
        var r = await GetResourceAsync(resourceId, ct);
        if (to <= from) throw new SlateException("'to' must be after 'from'.");
        if (to - from > _o.MaxSlotRange) throw new SlateException($"Ask for at most {_o.MaxSlotRange.TotalDays:0} days of slots at a time.");
        var length = duration ?? r.SlotDuration;
        if (length <= TimeSpan.Zero || length > r.MaxDuration) throw new SlateException("The requested duration is not allowed for this resource.");
        if (!r.Active) return [];
        var existing = await store.ListForResourceAsync(resourceId, from - r.BufferBefore - r.BufferAfter, to + r.BufferBefore + r.BufferAfter + length, activeOnly: true, ct);
        return Scheduling.Slots(r, existing, from, to, length, time.GetUtcNow());
    }

    // ---- bookings -----------------------------------------------------------------------------------------------

    /// <summary>All the rules a time must satisfy. Throws <see cref="BookingRejectedException"/>; conflicts are checked against <paramref name="existing"/> (excluding the booking being moved).</summary>
    private void Validate(Resource r, DateTimeOffset start, DateTimeOffset end, int attendees, IEnumerable<Booking> existing, bool overrideRules, DateTimeOffset now)
    {
        if (!r.Active) throw new BookingRejectedException(BookingRejection.ResourceInactive, $"'{r.Name}' is not accepting bookings.");
        if (end <= start) throw new BookingRejectedException(BookingRejection.InvalidTime, "The booking must end after it starts.");
        if (end - start > r.MaxDuration) throw new BookingRejectedException(BookingRejection.TooLong, $"Bookings of '{r.Name}' can last at most {r.MaxDuration}.");
        if (attendees < 1) throw new BookingRejectedException(BookingRejection.InvalidTime, "At least one attendee is required.");
        if (!overrideRules)
        {
            if (start < now + r.MinNotice) throw new BookingRejectedException(BookingRejection.TooSoon, $"'{r.Name}' needs at least {r.MinNotice} notice.");
            if (r.MaxAdvance is { } adv && start > now + adv) throw new BookingRejectedException(BookingRejection.TooFarAhead, $"'{r.Name}' can't be booked more than {adv} ahead.");
            if (!Scheduling.Covered(r, start, end)) throw new BookingRejectedException(BookingRejection.OutsideAvailability, $"'{r.Name}' is not available at that time.");
        }
        if (attendees > r.Capacity) throw new BookingRejectedException(BookingRejection.OverCapacity, $"'{r.Name}' seats at most {r.Capacity}.");
        if (!Scheduling.HasRoom(r, existing, start, end, attendees))
            throw new BookingRejectedException(r.Capacity == 1 ? BookingRejection.Conflict : BookingRejection.OverCapacity, r.Capacity == 1 ? "That time is already booked." : "There is not enough room left at that time.");
    }

    public async Task<Booking> BookAsync(BookingRequest req, CancellationToken ct = default)
    {
        var tenantId = tenants.RequireTenantId();
        if (string.IsNullOrWhiteSpace(req.CustomerRef)) throw new SlateException("CustomerRef is required.");
        if (req.IdempotencyKey is { } key0 && await store.FindBookingByKeyAsync(key0, ct) is { } prior) return prior;

        for (var attempt = 0; attempt <= _o.MaxRetries; attempt++)
        {
            var r = await GetResourceAsync(req.ResourceId, ct);
            var start = req.Start; var end = start + (req.Duration ?? r.SlotDuration);
            var now = time.GetUtcNow();
            var existing = await store.ListForResourceAsync(r.Id, start - r.BufferBefore - r.BufferAfter, end + r.BufferBefore + r.BufferAfter, activeOnly: true, ct);
            try { Validate(r, start, end, req.Attendees, existing, req.OverrideRules, now); }
            catch (BookingRejectedException) when (req.IdempotencyKey is not null)
            {
                // the "conflict" may be our own request having just been committed by a parallel retry
                if (await store.FindBookingByKeyAsync(req.IdempotencyKey, ct) is { } same) return same;
                throw;
            }

            var booking = new Booking
            {
                Id = Guid.NewGuid(), TenantId = tenantId, ResourceId = r.Id, Start = start, End = end, Status = req.Confirm ? BookingStatus.Confirmed : BookingStatus.Pending,
                CustomerRef = req.CustomerRef, Contact = req.Contact, Attendees = req.Attendees, Notes = req.Notes, IdempotencyKey = req.IdempotencyKey, CreatedAt = now, UpdatedAt = now,
            };
            bool added;
            try { added = await store.TryAddBookingAsync(booking, r.Rev, ct); }
            catch (SlateConflictException) when (req.IdempotencyKey is not null)
            {
                // lost a race on the idempotency key: hand back the winner's booking
                return await store.FindBookingByKeyAsync(req.IdempotencyKey, ct) ?? throw new SlateConflictException($"Idempotency key '{req.IdempotencyKey}' is already used.");
            }
            if (!added) { await Task.Delay(Random.Shared.Next(1, 6), ct); continue; }   // someone booked (or edited the resource) between our read and write: re-validate against the new state

            await PublishAsync(new BookingCreated(booking.Id, r.Id, start, end, booking.CustomerRef, req.Confirm));
            return booking;
        }
        throw new SlateConflictException("The resource is too busy right now; please retry.");
    }

    private async Task<Booking> GetBookingAsyncOrThrow(Guid id, CancellationToken ct) { tenants.RequireTenantId(); return await store.GetBookingAsync(id, ct) ?? throw new BookingNotFoundException(id); }
    public Task<Booking> GetBookingAsync(Guid id, CancellationToken ct = default) => GetBookingAsyncOrThrow(id, ct);
    public Task<IReadOnlyList<Booking>> ListBookingsAsync(BookingQuery? q = null, CancellationToken ct = default) { tenants.RequireTenantId(); return store.QueryBookingsAsync(q ?? new BookingQuery(), ct); }

    /// <summary>Loads, mutates and saves a booking, retrying on concurrent modification. <paramref name="change"/> may throw to abort.</summary>
    private async Task<Booking> UpdateBookingAsync(Guid id, Func<Booking, Resource, Task<long?>> change, CancellationToken ct)
    {
        for (var attempt = 0; attempt <= _o.MaxRetries; attempt++)
        {
            var b = await GetBookingAsyncOrThrow(id, ct);
            var r = await GetResourceAsync(b.ResourceId, ct);
            var resourceRev = await change(b, r);
            b.UpdatedAt = time.GetUtcNow();
            if (await store.TrySaveBookingAsync(b, resourceRev is null ? null : r.Rev, ct)) return b;
        }
        throw new SlateConflictException("The booking is being changed concurrently; please retry.");
    }

    public async Task<Booking> ConfirmAsync(Guid id, CancellationToken ct = default)
    {
        var b = await UpdateBookingAsync(id, (b, _) =>
        {
            if (b.Status == BookingStatus.Confirmed) return Task.FromResult<long?>(null);
            if (b.Status != BookingStatus.Pending) throw new InvalidBookingStateException($"A {b.Status} booking can't be confirmed.");
            b.Status = BookingStatus.Confirmed;
            return Task.FromResult<long?>(null);
        }, ct);
        await PublishAsync(new BookingConfirmed(b.Id, b.ResourceId));
        return b;
    }

    public async Task<CancellationResult> CancelAsync(Guid id, CancelOptions? options = null, CancellationToken ct = default)
    {
        CancellationDecision decision = new(true);
        var byStaff = options?.ByStaff ?? false;
        var b = await UpdateBookingAsync(id, (b, r) =>
        {
            if (!b.IsActive) throw new InvalidBookingStateException($"A {b.Status} booking can't be cancelled.");
            decision = PolicyFor(r).Evaluate(new CancellationContext(b, r, time.GetUtcNow(), byStaff, IsReschedule: false));
            if (!decision.Allowed && !byStaff) throw new CancellationNotAllowedException(decision);
            b.Status = BookingStatus.Cancelled; b.CancelledAt = time.GetUtcNow(); b.CancelReason = options?.Reason ?? decision.Reason; b.FeeFraction = byStaff ? 0 : decision.FeeFraction;
            return Task.FromResult<long?>(null);
        }, ct);
        await PublishAsync(new BookingCancelled(b.Id, b.ResourceId, b.CustomerRef, b.FeeFraction, b.CancelReason, byStaff));
        return new CancellationResult(b, decision);
    }

    public async Task<Booking> RescheduleAsync(Guid id, DateTimeOffset newStart, bool byStaff = false, CancellationToken ct = default)
    {
        var oldStart = default(DateTimeOffset);
        var b = await UpdateBookingAsync(id, async (b, r) =>
        {
            if (!b.IsActive) throw new InvalidBookingStateException($"A {b.Status} booking can't be rescheduled.");
            var now = time.GetUtcNow();
            var decision = PolicyFor(r).Evaluate(new CancellationContext(b, r, now, byStaff, IsReschedule: true));
            if (!decision.Allowed && !byStaff) throw new CancellationNotAllowedException(decision);

            oldStart = b.Start;
            var length = b.End - b.Start;
            var (start, end) = (newStart, newStart + length);
            var others = (await store.ListForResourceAsync(r.Id, start - r.BufferBefore - r.BufferAfter, end + r.BufferBefore + r.BufferAfter, activeOnly: true, ct)).Where(x => x.Id != b.Id);
            Validate(r, start, end, b.Attendees, others, overrideRules: byStaff, now);
            (b.Start, b.End) = (start, end);
            if (!byStaff) b.FeeFraction = Math.Max(b.FeeFraction, decision.FeeFraction);
            b.RemindersSent = [];                                    // reminders are for the new time
            return r.Rev;                                            // guard against a concurrent booking on the same resource
        }, ct);
        await PublishAsync(new BookingRescheduled(b.Id, b.ResourceId, oldStart, b.Start));
        return b;
    }

    public async Task<Booking> MarkNoShowAsync(Guid id, CancellationToken ct = default)
    {
        NoShowDecision decision = new();
        var b = await UpdateBookingAsync(id, (b, r) =>
        {
            if (!b.IsActive) throw new InvalidBookingStateException($"A {b.Status} booking can't be marked as a no-show.");
            if (time.GetUtcNow() < b.Start) throw new InvalidBookingStateException("A booking can't be a no-show before it starts.");
            decision = NoShowFor(r).Evaluate(new NoShowContext(b, r, time.GetUtcNow()));
            b.Status = BookingStatus.NoShow; b.FeeFraction = decision.FeeFraction; b.CancelReason = decision.Reason;
            return Task.FromResult<long?>(null);
        }, ct);
        await PublishAsync(new BookingNoShow(b.Id, b.ResourceId, b.CustomerRef, decision.FeeFraction, decision.BlockFutureBookings));
        return b;
    }

    public Task<Booking> CompleteAsync(Guid id, CancellationToken ct = default) => UpdateBookingAsync(id, (b, _) =>
    {
        if (b.Status == BookingStatus.Completed) return Task.FromResult<long?>(null);
        if (b.Status != BookingStatus.Confirmed) throw new InvalidBookingStateException($"Only confirmed bookings can be completed (this one is {b.Status}).");
        if (time.GetUtcNow() < b.Start) throw new InvalidBookingStateException("A booking can't be completed before it starts.");
        b.Status = BookingStatus.Completed;
        return Task.FromResult<long?>(null);
    }, ct);

    private ICancellationPolicy PolicyFor(Resource r) => r.PolicyName is null ? (_cancel.GetValueOrDefault("default") ?? DefaultPolicies.Cancellation)
        : _cancel.TryGetValue(r.PolicyName, out var p) ? p : throw new SlateException($"Resource '{r.Name}' names cancellation policy '{r.PolicyName}', which is not registered.");

    private INoShowPolicy NoShowFor(Resource r) => r.PolicyName is null ? (_noShow.GetValueOrDefault("default") ?? DefaultPolicies.NoShow)
        : _noShow.TryGetValue(r.PolicyName, out var p) ? p : (_noShow.GetValueOrDefault("default") ?? DefaultPolicies.NoShow);

    private async Task PublishAsync<T>(T evt) where T : notnull
    {
        if (sp.GetService<IEventBus>() is not { } bus) return;
        try { await bus.PublishAsync(evt); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Publishing {Event} failed", typeof(T).Name); }
    }
}

/// <summary>Sends reminders through Signal, once per configured offset per booking.</summary>
internal sealed class ReminderService(ISlateStore store, ITenantContextAccessor tenants, IServiceProvider sp, IOptions<SlateOptions> options, TimeProvider time, ILogger<ReminderService> logger)
{
    private readonly SlateOptions _o = options.Value;

    public async Task<int> SendDueAsync(CancellationToken ct)
    {
        if (_o.ReminderOffsets.Count == 0) return 0;
        if (sp.GetService<INotificationService>() is not { } notifications) { logger.LogWarning("Reminders are configured but Signal (INotificationService) is not registered"); return 0; }

        var now = time.GetUtcNow();
        var candidates = await store.ListConfirmedStartingBetweenAsync(now, now + _o.ReminderOffsets.Max(), ct);
        var sent = 0;
        foreach (var candidate in candidates)
        {
            if (candidate.Contact is null) continue;
            var due = _o.ReminderOffsets.Where(o => now >= candidate.Start - o && !candidate.RemindersSent.Contains(XmlConvert.ToString(o))).ToList();
            if (due.Count == 0) continue;

            using var _ = tenants.Use(candidate.TenantId);
            try
            {
                var resource = await store.GetResourceAsync(candidate.ResourceId, ct);
                if (resource is null) continue;
                var offset = due.Min();                                            // after downtime several may be due at once: send the most recent one
                var zone = Scheduling.Zone(resource);
                var localStart = TimeZoneInfo.ConvertTime(candidate.Start, zone); var localEnd = TimeZoneInfo.ConvertTime(candidate.End, zone);
                await notifications.SendAsync(new NotificationRequest
                {
                    Channel = candidate.Contact.Channel, Recipient = candidate.Contact.Recipient, TemplateKey = _o.ReminderTemplateKey, Locale = candidate.Contact.Locale,
                    IdempotencyKey = $"slate:reminder:{candidate.Id}:{XmlConvert.ToString(offset)}",
                    Data = new System.Text.Json.Nodes.JsonObject
                    {
                        ["bookingId"] = candidate.Id.ToString(), ["resourceName"] = resource.Name, ["start"] = candidate.Start, ["end"] = candidate.End,
                        ["startLocal"] = localStart.ToString("yyyy-MM-dd HH:mm"), ["endLocal"] = localEnd.ToString("HH:mm"), ["timeZone"] = resource.TimeZoneId, ["hoursBefore"] = Math.Round(offset.TotalHours, 2),
                    },
                }, ct);
                await MarkAsync(candidate.Id, due.Select(XmlConvert.ToString), ct);
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Reminder for booking {Booking} failed; it will be retried", candidate.Id); }
        }
        return sent;
    }

    private async Task MarkAsync(Guid bookingId, IEnumerable<string> keys, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var b = await store.GetBookingAsync(bookingId, ct);
            if (b is null) return;
            foreach (var k in keys) if (!b.RemindersSent.Contains(k)) b.RemindersSent.Add(k);
            if (await store.TrySaveBookingAsync(b, null, ct)) return;
        }
    }
}
