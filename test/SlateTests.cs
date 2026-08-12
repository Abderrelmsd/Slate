using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Bedrock;
using Mesh;
using Metronome;
using Signal;
using Slate.Data;

namespace Slate.Tests;

public sealed class FakeTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

public sealed class FakeNotifications(ITenantContext tenant) : INotificationService
{
    public List<(NotificationRequest Request, string? Tenant)> Sent { get; } = [];
    public Func<NotificationRequest, bool>? FailWhen;

    public Task<NotificationRecord> SendAsync(NotificationRequest request, CancellationToken ct = default)
    {
        if (FailWhen?.Invoke(request) == true) throw new InvalidOperationException("provider down");
        lock (Sent) Sent.Add((request, tenant.TenantId));
        return Task.FromResult(new NotificationRecord(Guid.NewGuid(), tenant.TenantId ?? "", request.Channel, request.TemplateKey, request.Recipient, NotificationStatus.Queued, null, null, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
    }
}

internal sealed class InMemorySlateDb(InMemoryDatabaseRoot root, string name, ITenantContext ambient) : ISlateDbFactory
{
    private SlateDb Make(ITenantContext t) => new(new DbContextOptionsBuilder<SlateDb>().UseInMemoryDatabase(name, root).AddInterceptors(new TenantSaveChangesInterceptor(t)).Options, t);
    public SlateDb CreateTenant() => Make(ambient);
    public SlateDb CreateSystem() => Make(FixedTenantContext.System);
}

public sealed class Env : IAsyncDisposable
{
    // Monday 16 March 2026, 06:00 UTC = 07:00 in Paris (CET; summer time starts on 29 March)
    public static readonly DateTimeOffset T0 = new(2026, 3, 16, 6, 0, 0, TimeSpan.Zero);
    public FakeTime Time { get; } = new(T0);
    public ServiceProvider Sp { get; }
    public List<string> Events { get; } = [];
    public FakeNotifications Notifications { get; }
    public ISlate Slate => Sp.GetRequiredService<ISlate>();
    public ITenantContextAccessor Tenants => Sp.GetRequiredService<ITenantContextAccessor>();

    public Env(Action<IServiceCollection>? more = null, Action<SlateOptions>? configure = null, bool ef = false)
    {
        var s = new ServiceCollection();
        s.AddLogging(b => b.SetMinimumLevel(LogLevel.None));
        s.AddSingleton<TimeProvider>(Time);
        var ambient = new AmbientTenantContext();
        s.AddSingleton(ambient); s.AddSingleton<ITenantContextAccessor>(ambient); s.AddSingleton<ITenantContext>(ambient);
        Notifications = new FakeNotifications(ambient);
        s.AddSingleton<INotificationService>(Notifications);
        s.AddMesh(); s.AddMetronome();
        if (ef) { s.AddSingleton<ISlateDbFactory>(new InMemorySlateDb(new InMemoryDatabaseRoot(), Guid.NewGuid().ToString(), ambient)); s.AddSingleton<ISlateStore, EfSlateStore>(); }
        s.AddSlate(configure);
        more?.Invoke(s);
        Sp = s.BuildServiceProvider();
        Sp.GetRequiredService<IEventBus>().SubscribeRaw(null, (e, _) => { lock (Events) Events.Add(e.EventName); return Task.CompletedTask; });
    }

    public ValueTask DisposeAsync() => Sp.DisposeAsync();

    public static readonly DayOfWeek[] Weekdays = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
    public static AvailabilityRule Hours(int fromHour, int toHour, params DayOfWeek[] days) => new(Guid.Empty, days.Length == 0 ? Weekdays : days, new TimeOnly(fromHour, 0), new TimeOnly(toHour, 0));

    /// <summary>A Paris practice: Mon–Fri 09–12 and 14–17, 30-minute slots.</summary>
    public async Task<Resource> Practice(Action<ResourceSpecBuilder>? tweak = null)
    {
        var b = new ResourceSpecBuilder(); tweak?.Invoke(b);
        var r = await Slate.CreateResourceAsync(new ResourceSpec
        {
            Name = b.Name, TimeZoneId = "Europe/Paris", Capacity = b.Capacity, SlotDuration = b.Slot, BufferBefore = b.BufferBefore, BufferAfter = b.BufferAfter, MinNotice = b.MinNotice, MaxAdvance = b.MaxAdvance,
            PolicyName = b.Policy, MaxDuration = b.MaxDuration,
        });
        return await Slate.SetAvailabilityAsync(r.Id, [Hours(9, 12), Hours(14, 17)]);
    }

    public sealed class ResourceSpecBuilder
    {
        public string Name = "Dr Who"; public int Capacity = 1; public TimeSpan Slot = TimeSpan.FromMinutes(30); public TimeSpan BufferBefore, BufferAfter, MinNotice; public TimeSpan? MaxAdvance;
        public string? Policy; public TimeSpan MaxDuration = TimeSpan.FromHours(8);
    }

    public static DateTimeOffset Paris(int y, int m, int d, int h, int min = 0)
        => new(new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified), TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris").GetUtcOffset(new DateTime(y, m, d, h, min, 0)));

    public static BookingRequest Req(Resource r, DateTimeOffset start, string customer = "cust-1", TimeSpan? duration = null, bool confirm = false, int attendees = 1, string? key = null, BookingContact? contact = null, bool overrideRules = false)
        => new() { ResourceId = r.Id, Start = start, CustomerRef = customer, Duration = duration, Confirm = confirm, Attendees = attendees, IdempotencyKey = key, Contact = contact, OverrideRules = overrideRules };
}

public class AvailabilityTests
{
    [Fact]
    public async Task Slots_follow_the_weekly_rules_in_the_resources_time_zone()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();

        var slots = await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 16, 0), Env.Paris(2026, 3, 17, 0));
        Assert.Equal(12, slots.Count);                                                          // 6 in the morning, 6 in the afternoon
        Assert.Equal(Env.Paris(2026, 3, 16, 9), slots[0].Start);
        Assert.Equal(new DateTimeOffset(2026, 3, 16, 8, 0, 0, TimeSpan.Zero), slots[0].Start);  // 09:00 CET = 08:00Z
        Assert.Equal(Env.Paris(2026, 3, 16, 11, 30), slots[5].Start);
        Assert.Equal(Env.Paris(2026, 3, 16, 14), slots[6].Start);                               // nothing over lunch
        Assert.Equal(Env.Paris(2026, 3, 16, 17), slots[^1].End);

        Assert.Empty(await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 21, 0), Env.Paris(2026, 3, 23, 0)));   // the weekend
        Assert.Equal(10, (await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 16, 0), Env.Paris(2026, 3, 17, 0), TimeSpan.FromHours(1))).Count);   // 1-hour bookings still start every 30 minutes: 5 + 5
        Assert.Equal(60, (await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 16, 0), Env.Paris(2026, 3, 21, 0))).Count);
    }

    [Fact]
    public async Task Daylight_saving_shifts_the_utc_time_but_not_the_local_time()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        var before = (await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 27, 0), Env.Paris(2026, 3, 28, 0)))[0];      // Friday, CET
        var after = (await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 30, 0), Env.Paris(2026, 3, 31, 0)))[0];       // Monday after the change, CEST
        Assert.Equal(new DateTimeOffset(2026, 3, 27, 8, 0, 0, TimeSpan.Zero), before.Start);
        Assert.Equal(new DateTimeOffset(2026, 3, 30, 7, 0, 0, TimeSpan.Zero), after.Start);
        Assert.Equal(9, TimeZoneInfo.ConvertTime(after.Start, TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris")).Hour);
    }

    [Fact]
    public async Task Exceptions_close_or_open_time_and_rules_can_be_date_bounded()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        var day = new DateOnly(2026, 3, 17);

        await env.Slate.AddExceptionAsync(r.Id, new AvailabilityException(Guid.Empty, ExceptionKind.Closed, day, day) { Reason = "Holiday" });
        Assert.Empty(await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 17, 0), Env.Paris(2026, 3, 18, 0)));

        var wed = new DateOnly(2026, 3, 18);
        await env.Slate.AddExceptionAsync(r.Id, new AvailabilityException(Guid.Empty, ExceptionKind.Closed, wed, wed) { Start = new TimeOnly(10, 0), End = new TimeOnly(11, 0) });
        var wedSlots = await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 18, 0), Env.Paris(2026, 3, 19, 0));
        Assert.Equal(10, wedSlots.Count);
        Assert.DoesNotContain(wedSlots, s => s.Start >= Env.Paris(2026, 3, 18, 10) && s.Start < Env.Paris(2026, 3, 18, 11));

        var sat = new DateOnly(2026, 3, 21);
        var opened = await env.Slate.AddExceptionAsync(r.Id, new AvailabilityException(Guid.Empty, ExceptionKind.Open, sat, sat) { Start = new TimeOnly(10, 0), End = new TimeOnly(12, 0) });
        Assert.Equal(4, (await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 21, 0), Env.Paris(2026, 3, 22, 0))).Count);

        await env.Slate.RemoveExceptionAsync(r.Id, opened.Exceptions.Single(e => e.Kind == ExceptionKind.Open).Id);
        Assert.Empty(await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 21, 0), Env.Paris(2026, 3, 22, 0)));

        await env.Slate.SetAvailabilityAsync(r.Id, [Env.Hours(9, 10, DayOfWeek.Monday) with { ValidFrom = new DateOnly(2026, 3, 23), ValidTo = new DateOnly(2026, 3, 23) }]);   // only Monday the 23rd
        Assert.Empty(await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 16, 0), Env.Paris(2026, 3, 23, 0)));
        Assert.Equal(2, (await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 23, 0), Env.Paris(2026, 3, 30, 0))).Count);
    }

    [Fact]
    public async Task Overlapping_windows_merge_and_invalid_rules_are_rejected()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        await env.Slate.SetAvailabilityAsync(r.Id, [Env.Hours(9, 12, DayOfWeek.Monday), Env.Hours(11, 15, DayOfWeek.Monday)]);
        var slots = await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 16, 0), Env.Paris(2026, 3, 17, 0));
        Assert.Equal(12, slots.Count);                                                         // 09:00–15:00 as one window, no duplicates
        Assert.Equal(slots.Count, slots.Select(s => s.Start).Distinct().Count());

        await Assert.ThrowsAsync<SlateException>(() => env.Slate.SetAvailabilityAsync(r.Id, [Env.Hours(12, 9)]));
        await Assert.ThrowsAsync<SlateException>(() => env.Slate.SetAvailabilityAsync(r.Id, [new AvailabilityRule(Guid.Empty, [], new TimeOnly(9, 0), new TimeOnly(10, 0))]));
        await Assert.ThrowsAsync<SlateException>(() => env.Slate.AddExceptionAsync(r.Id, new AvailabilityException(Guid.Empty, ExceptionKind.Closed, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 1))));
        await Assert.ThrowsAsync<SlateException>(() => env.Slate.AddExceptionAsync(r.Id, new AvailabilityException(Guid.Empty, ExceptionKind.Closed, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 1)) { Start = new TimeOnly(9, 0) }));
    }

    [Fact]
    public async Task Resource_settings_are_validated()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        await Assert.ThrowsAsync<SlateException>(() => env.Slate.CreateResourceAsync(new ResourceSpec { Name = "x", TimeZoneId = "Mars/Olympus" }));
        await Assert.ThrowsAsync<SlateException>(() => env.Slate.CreateResourceAsync(new ResourceSpec { Name = "x", Capacity = 0 }));
        await Assert.ThrowsAsync<SlateException>(() => env.Slate.CreateResourceAsync(new ResourceSpec { Name = " " }));
        await Assert.ThrowsAsync<SlateException>(() => env.Slate.CreateResourceAsync(new ResourceSpec { Name = "x", SlotDuration = TimeSpan.Zero }));
        var r = await env.Practice();
        var updated = await env.Slate.UpdateResourceAsync(r.Id, new ResourceSpec { Name = "Dr Who (renamed)", TimeZoneId = "Europe/London" }, active: false);
        Assert.Equal(("Dr Who (renamed)", "Europe/London", false), (updated.Name, updated.TimeZoneId, updated.Active));
        Assert.Empty(await env.Slate.GetSlotsAsync(r.Id, Env.T0, Env.T0.AddDays(1)));            // inactive resources offer nothing
        Assert.Single(await env.Slate.ListResourcesAsync());
        Assert.Empty(await env.Slate.ListResourcesAsync(activeOnly: true));
        Assert.Empty(await env.Slate.ListResourcesAsync(ResourceKind.Room));
    }
}

public class BookingTests
{
    private static readonly DateTimeOffset Mon10 = Env.Paris(2026, 3, 16, 10);

    [Fact]
    public async Task Overlapping_bookings_are_rejected_but_back_to_back_ones_are_fine()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        var first = await env.Slate.BookAsync(Env.Req(r, Mon10));                                 // 10:00–10:30

        async Task<BookingRejection> Reject(DateTimeOffset start, TimeSpan? d = null) => (await Assert.ThrowsAsync<BookingRejectedException>(() => env.Slate.BookAsync(Env.Req(r, start, "other", d)))).Reason;
        Assert.Equal(BookingRejection.Conflict, await Reject(Mon10));
        Assert.Equal(BookingRejection.Conflict, await Reject(Mon10.AddMinutes(15)));
        Assert.Equal(BookingRejection.Conflict, await Reject(Mon10.AddMinutes(-15)));
        Assert.Equal(BookingRejection.Conflict, await Reject(Mon10.AddMinutes(-30), TimeSpan.FromHours(2)));   // swallowing it

        await env.Slate.BookAsync(Env.Req(r, Mon10.AddMinutes(30), "b"));                         // adjacent after
        await env.Slate.BookAsync(Env.Req(r, Mon10.AddMinutes(-30), "c"));                        // adjacent before
        Assert.Equal(BookingStatus.Pending, first.Status);

        var free = await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 16, 0), Env.Paris(2026, 3, 17, 0));
        Assert.Equal(9, free.Count);
        Assert.DoesNotContain(free, s => s.Start >= Mon10.AddMinutes(-30) && s.Start < Mon10.AddHours(1));
    }

    [Fact]
    public async Task Buffers_block_the_time_around_a_booking()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice(b => { b.BufferBefore = TimeSpan.FromMinutes(10); b.BufferAfter = TimeSpan.FromMinutes(20); });
        await env.Slate.BookAsync(Env.Req(r, Mon10));                                             // occupies 09:50–10:50
        await Assert.ThrowsAsync<BookingRejectedException>(() => env.Slate.BookAsync(Env.Req(r, Mon10.AddMinutes(30))));      // 10:30 (its own buffer would overlap)
        await Assert.ThrowsAsync<BookingRejectedException>(() => env.Slate.BookAsync(Env.Req(r, Mon10.AddMinutes(-30))));     // 09:30–10:00, +20 after → into 10:00
        await env.Slate.BookAsync(Env.Req(r, Mon10.AddMinutes(90), "later"));                     // 11:30 clears 10:50 and 11:20
        var slots = await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 16, 9), Env.Paris(2026, 3, 16, 12));
        Assert.All(slots, s => Assert.False(s.Start < Mon10.AddMinutes(50) && s.End > Mon10.AddMinutes(-10) - TimeSpan.FromMinutes(20)));
    }

    [Fact]
    public async Task Capacity_allows_concurrent_bookings_counting_attendees_up_to_the_limit()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice(b => { b.Name = "Yoga class"; b.Capacity = 10; b.Slot = TimeSpan.FromHours(1); });
        await env.Slate.BookAsync(Env.Req(r, Mon10, "a", TimeSpan.FromHours(1), attendees: 4));
        await env.Slate.BookAsync(Env.Req(r, Mon10, "b", TimeSpan.FromHours(1), attendees: 5));
        var full = await Assert.ThrowsAsync<BookingRejectedException>(() => env.Slate.BookAsync(Env.Req(r, Mon10, "c", TimeSpan.FromHours(1), attendees: 2)));
        Assert.Equal(BookingRejection.OverCapacity, full.Reason);
        await env.Slate.BookAsync(Env.Req(r, Mon10, "d", TimeSpan.FromHours(1), attendees: 1));                                // exactly full
        var tooBig = await Assert.ThrowsAsync<BookingRejectedException>(() => env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 16, 14), "e", TimeSpan.FromHours(1), attendees: 11)));
        Assert.Equal(BookingRejection.OverCapacity, tooBig.Reason);
        Assert.DoesNotContain(await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 16, 9), Env.Paris(2026, 3, 16, 12)), s => s.Start == Mon10);
    }

    [Fact]
    public async Task Times_outside_availability_notice_advance_and_duration_limits_are_rejected_unless_staff_override()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice(b => { b.MinNotice = TimeSpan.FromHours(4); b.MaxAdvance = TimeSpan.FromDays(10); b.MaxDuration = TimeSpan.FromHours(2); });

        async Task<BookingRejection> Why(BookingRequest req) => (await Assert.ThrowsAsync<BookingRejectedException>(() => env.Slate.BookAsync(req))).Reason;
        Assert.Equal(BookingRejection.OutsideAvailability, await Why(Env.Req(r, Env.Paris(2026, 3, 16, 12))));                 // lunch
        Assert.Equal(BookingRejection.OutsideAvailability, await Why(Env.Req(r, Env.Paris(2026, 3, 21, 10))));                 // Saturday
        Assert.Equal(BookingRejection.OutsideAvailability, await Why(Env.Req(r, Env.Paris(2026, 3, 17, 11, 45), duration: TimeSpan.FromHours(1))));   // runs into lunch
        Assert.Equal(BookingRejection.TooSoon, await Why(Env.Req(r, Env.Paris(2026, 3, 16, 9))));                               // 08:00Z is 2h away, needs 4h
        Assert.Equal(BookingRejection.TooFarAhead, await Why(Env.Req(r, Env.Paris(2026, 3, 30, 10))));                          // 14 days out, max 10
        Assert.Equal(BookingRejection.TooLong, await Why(Env.Req(r, Env.Paris(2026, 3, 16, 14), duration: TimeSpan.FromHours(3))));
        Assert.Equal(BookingRejection.InvalidTime, await Why(Env.Req(r, Env.Paris(2026, 3, 16, 14), duration: TimeSpan.FromMinutes(-5))));

        var overridden = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 16, 9), overrideRules: true));               // staff can book inside the notice window
        Assert.Equal(BookingStatus.Pending, overridden.Status);
        var outside = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 16, 12, 30), "vip", overrideRules: true));        // …and outside hours
        Assert.NotNull(outside);
        await Assert.ThrowsAsync<BookingRejectedException>(() => env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 16, 9), "x", overrideRules: true)));   // but never over a conflict

        await env.Slate.UpdateResourceAsync(r.Id, new ResourceSpec { Name = r.Name, TimeZoneId = r.TimeZoneId }, active: false);
        Assert.Equal(BookingRejection.ResourceInactive, await Why(Env.Req(r, Env.Paris(2026, 3, 17, 10))));
    }

    [Fact]
    public async Task Concurrent_requests_for_the_same_slot_produce_exactly_one_booking()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        var attempts = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            try { return await env.Slate.BookAsync(Env.Req(r, Mon10, $"cust-{i}")); }
            catch (BookingRejectedException) { return null; }
        }));
        var results = await Task.WhenAll(attempts);
        Assert.Single(results.Where(b => b is not null));
        Assert.Single(await env.Slate.ListBookingsAsync(new BookingQuery { ResourceId = r.Id }));
    }

    [Fact]
    public async Task The_database_store_refuses_a_booking_made_against_a_stale_resource_revision()
    {
        await using var env = new Env(ef: true);
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        var store = env.Sp.GetRequiredService<ISlateStore>();
        Booking Make(int h) => new() { Id = Guid.NewGuid(), TenantId = "acme", ResourceId = r.Id, Start = Env.Paris(2026, 3, 17, h), End = Env.Paris(2026, 3, 17, h, 30), CustomerRef = "c", CreatedAt = env.Time.Now, UpdatedAt = env.Time.Now };

        var fresh = (await store.GetResourceAsync(r.Id, default))!;
        Assert.True(await store.TryAddBookingAsync(Make(10), fresh.Rev, default));
        Assert.False(await store.TryAddBookingAsync(Make(11), fresh.Rev, default));               // someone else booked in between: the caller must re-validate
        var refreshed = (await store.GetResourceAsync(r.Id, default))!;
        Assert.Equal(fresh.Rev + 1, refreshed.Rev);
        Assert.True(await store.TryAddBookingAsync(Make(11), refreshed.Rev, default));
    }

    [Fact]
    public async Task Concurrent_requests_for_different_slots_all_succeed()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        var slots = (await env.Slate.GetSlotsAsync(r.Id, Env.Paris(2026, 3, 17, 0), Env.Paris(2026, 3, 18, 0))).Take(10).ToList();
        var results = await Task.WhenAll(slots.Select((s, i) => Task.Run(() => env.Slate.BookAsync(Env.Req(r, s.Start, $"c{i}")))));
        Assert.Equal(10, results.Select(b => b.Id).Distinct().Count());
    }

    [Fact]
    public async Task Idempotency_keys_return_the_original_booking()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        var a = await env.Slate.BookAsync(Env.Req(r, Mon10, key: "req-1"));
        var b = await env.Slate.BookAsync(Env.Req(r, Mon10, key: "req-1"));                       // a retried request: not a conflict with itself
        Assert.Equal(a.Id, b.Id);
        Assert.Single(await env.Slate.ListBookingsAsync());
        var racing = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => env.Slate.BookAsync(Env.Req(r, Mon10.AddHours(1), key: "req-2")))));
        Assert.Single(racing.Select(x => x.Id).Distinct());
    }

    [Fact]
    public async Task Bookings_and_resources_are_isolated_per_tenant()
    {
        await using var env = new Env();
        Resource r; Booking b;
        using (env.Tenants.Use("acme")) { r = await env.Practice(); b = await env.Slate.BookAsync(Env.Req(r, Mon10)); }
        using (env.Tenants.Use("globex"))
        {
            await Assert.ThrowsAsync<ResourceNotFoundException>(() => env.Slate.GetResourceAsync(r.Id));
            await Assert.ThrowsAsync<BookingNotFoundException>(() => env.Slate.GetBookingAsync(b.Id));
            await Assert.ThrowsAsync<ResourceNotFoundException>(() => env.Slate.BookAsync(Env.Req(r, Mon10.AddHours(1))));
            await Assert.ThrowsAsync<BookingNotFoundException>(() => env.Slate.CancelAsync(b.Id));
            Assert.Empty(await env.Slate.ListBookingsAsync());
            Assert.Empty(await env.Slate.ListResourcesAsync());
        }
        await Assert.ThrowsAsync<TenantContextMissingException>(() => env.Slate.ListResourcesAsync());
    }

    [Fact]
    public async Task Deleting_a_resource_needs_no_active_future_bookings()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        var b = await env.Slate.BookAsync(Env.Req(r, Mon10));
        await Assert.ThrowsAsync<SlateException>(() => env.Slate.DeleteResourceAsync(r.Id));
        await env.Slate.CancelAsync(b.Id, new CancelOptions { ByStaff = true });
        await env.Slate.DeleteResourceAsync(r.Id);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => env.Slate.GetResourceAsync(r.Id));
        Assert.Empty(await env.Slate.ListBookingsAsync());
    }
}

public class LifecycleTests
{
    [Fact]
    public async Task Pending_bookings_are_confirmed_and_events_are_published()
    {
        foreach (var ef in new[] { false, true })
        {
            await using var env = new Env(ef: ef);
            using var _ = env.Tenants.Use("acme");
            var r = await env.Practice();
            var b = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 10)));
            Assert.Equal(BookingStatus.Pending, b.Status);
            var c = await env.Slate.ConfirmAsync(b.Id);
            Assert.Equal(BookingStatus.Confirmed, c.Status);
            await env.Slate.ConfirmAsync(b.Id);                                                      // idempotent
            Assert.Equal(["slate.booking-created", "slate.booking-confirmed", "slate.booking-confirmed"], env.Events);
            Assert.Equal(BookingStatus.Confirmed, (await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 11), confirm: true))).Status);
        }
    }

    [Fact]
    public async Task Cancellation_follows_the_resources_policy_free_late_fee_or_refused()
    {
        await using var env = new Env(s => s.AddSlateCancellationPolicy(new FreeWindowCancellationPolicy("strict", TimeSpan.FromHours(48), lateFeeFraction: 0.5m, noCancelWithin: TimeSpan.FromHours(4))));
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice(b => b.Policy = "strict");
        var far = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 23, 10), "a"));          // 7 days away
        var soon = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 10), "b"));         // ~1 day away: inside 48h, outside 4h
        var imminent = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 16, 14), "c"));     // 7h away (13:00Z vs 06:00Z) — inside 48h, outside 4h too
        var veryClose = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 16, 9, 30), "d", overrideRules: true));   // 08:30Z: 2.5h away

        var free = await env.Slate.CancelAsync(far.Id, new CancelOptions { Reason = "changed mind" });
        Assert.Equal((BookingStatus.Cancelled, 0m, true), (free.Booking.Status, free.Booking.FeeFraction, free.Decision.Allowed));
        Assert.Equal("changed mind", free.Booking.CancelReason);

        var late = await env.Slate.CancelAsync(soon.Id);
        Assert.Equal(0.5m, late.Booking.FeeFraction);
        Assert.Contains("Late cancellation", late.Decision.Reason);

        var refused = await Assert.ThrowsAsync<CancellationNotAllowedException>(() => env.Slate.CancelAsync(veryClose.Id));
        Assert.Contains("within 4 hours", refused.Message);
        Assert.Equal(BookingStatus.Pending, (await env.Slate.GetBookingAsync(veryClose.Id)).Status);
        var staff = await env.Slate.CancelAsync(veryClose.Id, new CancelOptions { ByStaff = true, Reason = "clinic closed" });
        Assert.Equal((BookingStatus.Cancelled, 0m), (staff.Booking.Status, staff.Booking.FeeFraction));    // staff cancellations are always free

        Assert.Contains(env.Events, e => e == "slate.booking-cancelled");
        await Assert.ThrowsAsync<InvalidBookingStateException>(() => env.Slate.CancelAsync(far.Id));         // already cancelled
        var again = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 23, 10), "z"));                  // the freed slot can be booked again
        Assert.NotEqual(far.Id, again.Id);
        Assert.NotNull(imminent);
    }

    [Fact]
    public async Task The_default_policy_is_free_until_24_hours_before()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        var soon = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 16, 15)));
        var cancelled = await env.Slate.CancelAsync(soon.Id);
        Assert.True(cancelled.Decision.Allowed);
        Assert.Equal(0m, cancelled.Booking.FeeFraction);                                             // default policy has no fee, just no restriction
    }

    [Fact]
    public async Task Rescheduling_revalidates_frees_the_old_time_and_applies_the_policy()
    {
        await using var env = new Env(s => s.AddSlateCancellationPolicy(new FreeWindowCancellationPolicy("flex", TimeSpan.FromHours(24), 0.25m)));
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice(b => b.Policy = "flex");
        var other = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 18, 10), "other"));
        var b = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 20, 10), "me", confirm: true));

        await Assert.ThrowsAsync<BookingRejectedException>(() => env.Slate.RescheduleAsync(b.Id, other.Start));           // conflict
        await Assert.ThrowsAsync<BookingRejectedException>(() => env.Slate.RescheduleAsync(b.Id, Env.Paris(2026, 3, 20, 12)));   // lunch
        Assert.Equal(Env.Paris(2026, 3, 20, 10), (await env.Slate.GetBookingAsync(b.Id)).Start);                          // unchanged after failures

        var moved = await env.Slate.RescheduleAsync(b.Id, Env.Paris(2026, 3, 19, 10));
        Assert.Equal((Env.Paris(2026, 3, 19, 10), 0m), (moved.Start, moved.FeeFraction));
        await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 20, 10), "next"));                                         // the old time is free again

        env.Time.Now = Env.Paris(2026, 3, 18, 20);                                                                        // 14h before the new start
        var late = await env.Slate.RescheduleAsync(b.Id, Env.Paris(2026, 3, 19, 14));
        Assert.Equal(0.25m, late.FeeFraction);
        Assert.Contains("slate.booking-rescheduled", env.Events);

        var overlapSelf = await env.Slate.RescheduleAsync(b.Id, Env.Paris(2026, 3, 19, 14, 15), byStaff: true);           // moving within its own footprint isn't a conflict with itself
        Assert.Equal(Env.Paris(2026, 3, 19, 14, 15), overlapSelf.Start);
        await env.Slate.CancelAsync(b.Id, new CancelOptions { ByStaff = true });
        await Assert.ThrowsAsync<InvalidBookingStateException>(() => env.Slate.RescheduleAsync(b.Id, Env.Paris(2026, 3, 19, 10)));
    }

    [Fact]
    public async Task No_shows_apply_the_no_show_policy_only_after_the_start()
    {
        await using var env = new Env(s => s.AddSlateNoShowPolicy(new FlatNoShowPolicy("default", 1m, blockFutureBookings: true)));
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice();
        var b = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 16, 14), confirm: true));

        await Assert.ThrowsAsync<InvalidBookingStateException>(() => env.Slate.MarkNoShowAsync(b.Id));                       // hasn't started
        await Assert.ThrowsAsync<InvalidBookingStateException>(() => env.Slate.CompleteAsync(b.Id));
        env.Time.Now = Env.Paris(2026, 3, 16, 14, 45);
        var ns = await env.Slate.MarkNoShowAsync(b.Id);
        Assert.Equal((BookingStatus.NoShow, 1m), (ns.Status, ns.FeeFraction));
        Assert.Contains("slate.booking-no-show", env.Events);
        await Assert.ThrowsAsync<InvalidBookingStateException>(() => env.Slate.MarkNoShowAsync(b.Id));

        var done = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 16, 15), confirm: true));
        env.Time.Now = Env.Paris(2026, 3, 16, 15, 45);
        Assert.Equal(BookingStatus.Completed, (await env.Slate.CompleteAsync(done.Id)).Status);
        var pending = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 15)));
        env.Time.Now = Env.Paris(2026, 3, 17, 16);
        await Assert.ThrowsAsync<InvalidBookingStateException>(() => env.Slate.CompleteAsync(pending.Id));                    // only confirmed bookings complete
    }

    [Fact]
    public async Task Unknown_policies_fail_loudly_and_queries_filter_bookings()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var r = await env.Practice(b => b.Policy = "nonexistent");
        var b1 = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 10), "alice", confirm: true));
        var b2 = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 18, 10), "bob"));
        await Assert.ThrowsAsync<SlateException>(() => env.Slate.CancelAsync(b1.Id));

        Assert.Equal([b1.Id], (await env.Slate.ListBookingsAsync(new BookingQuery { CustomerRef = "alice" })).Select(b => b.Id));
        Assert.Equal([b2.Id], (await env.Slate.ListBookingsAsync(new BookingQuery { Status = BookingStatus.Pending })).Select(b => b.Id));
        Assert.Equal([b2.Id], (await env.Slate.ListBookingsAsync(new BookingQuery { From = Env.Paris(2026, 3, 18, 0), To = Env.Paris(2026, 3, 19, 0) })).Select(b => b.Id));
    }
}

public class ReminderTests
{
    private static readonly BookingContact Email = new(NotificationChannelType.Email, "pat@example.com", "fr-FR");

    private static async Task<(Resource R, Booking B)> Confirmed(Env env, DateTimeOffset start, BookingContact? contact = null)
    {
        var r = await env.Practice();
        return (r, await env.Slate.BookAsync(Env.Req(r, start, contact: contact ?? Email, confirm: true)));
    }

    [Fact]
    public async Task Reminders_go_out_once_per_offset_through_signal_in_the_bookings_tenant()
    {
        await using var env = new Env();
        Booking b;
        using (env.Tenants.Use("acme")) (_, b) = await Confirmed(env, Env.Paris(2026, 3, 18, 10));            // Wed 10:00 Paris = 09:00Z
        var reminders = env.Sp.GetRequiredService<ReminderService>();

        Assert.Equal(0, await reminders.SendDueAsync(default));                                                // 2 days out: nothing due yet
        env.Time.Now = b.Start.AddHours(-23);                                                                  // the 24h reminder is now due
        Assert.Equal(1, await reminders.SendDueAsync(default));
        Assert.Equal(0, await reminders.SendDueAsync(default));                                                // never twice
        env.Time.Now = b.Start.AddMinutes(-59);
        Assert.Equal(1, await reminders.SendDueAsync(default));                                                // the 1h reminder

        Assert.Equal(2, env.Notifications.Sent.Count);
        var (req, tenant) = env.Notifications.Sent[0];
        Assert.Equal("acme", tenant);
        Assert.Equal((NotificationChannelType.Email, "pat@example.com", "booking-reminder", "fr-FR"), (req.Channel, req.Recipient, req.TemplateKey, req.Locale));
        Assert.Equal("Dr Who", (string)req.Data!["resourceName"]!);
        Assert.Equal("2026-03-18 10:00", (string)req.Data["startLocal"]!);                                     // rendered in the resource's zone, not UTC
        Assert.Equal("Europe/Paris", (string)req.Data["timeZone"]!);
        Assert.Equal(24, (double)req.Data["hoursBefore"]!);
        Assert.Equal($"slate:reminder:{b.Id}:P1D", req.IdempotencyKey);                                       // Signal de-duplicates even if we retried
        Assert.Equal(["P1D", "PT1H"], (await GetBooking(env, b)).RemindersSent);
    }

    private static async Task<Booking> GetBooking(Env env, Booking b) { using var _ = env.Tenants.Use(b.TenantId); return await env.Slate.GetBookingAsync(b.Id); }

    [Fact]
    public async Task After_downtime_only_the_most_recent_due_reminder_is_sent_and_started_bookings_get_none()
    {
        await using var env = new Env();
        Booking b;
        using (env.Tenants.Use("acme")) (_, b) = await Confirmed(env, Env.Paris(2026, 3, 18, 10));
        var reminders = env.Sp.GetRequiredService<ReminderService>();

        env.Time.Now = b.Start.AddMinutes(-30);                                                                // both the 24h and the 1h reminder are overdue
        Assert.Equal(1, await reminders.SendDueAsync(default));
        Assert.Equal(1, env.Notifications.Sent.Count);
        Assert.Equal(1, (double)env.Notifications.Sent[0].Request.Data!["hoursBefore"]!);
        Assert.Equal(0, await reminders.SendDueAsync(default));                                                // both marked as sent

        await using var late = new Env();
        Booking lb;
        using (late.Tenants.Use("acme")) (_, lb) = await Confirmed(late, Env.Paris(2026, 3, 18, 10));
        late.Time.Now = lb.Start.AddMinutes(5);                                                                // already started
        Assert.Equal(0, await late.Sp.GetRequiredService<ReminderService>().SendDueAsync(default));
    }

    [Fact]
    public async Task Only_confirmed_bookings_with_contacts_get_reminders_and_rescheduling_resets_them()
    {
        await using var env = new Env();
        using (env.Tenants.Use("acme"))
        {
            var r = await env.Practice();
            await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 10), "pending", contact: Email));                         // not confirmed
            await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 11), "no-contact", confirm: true));
            var cancelled = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 14), "cancelled", contact: Email, confirm: true));
            await env.Slate.CancelAsync(cancelled.Id, new CancelOptions { ByStaff = true });
            var moving = await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 15), "moving", contact: Email, confirm: true));

            var reminders = env.Sp.GetRequiredService<ReminderService>();
            env.Time.Now = Env.Paris(2026, 3, 17, 9);
            Assert.Equal(1, await reminders.SendDueAsync(default));                                            // only "moving"
            Assert.Equal("P1D", (await env.Slate.GetBookingAsync(moving.Id)).RemindersSent.First());

            await env.Slate.RescheduleAsync(moving.Id, Env.Paris(2026, 3, 17, 16), byStaff: true);
            Assert.Empty((await env.Slate.GetBookingAsync(moving.Id)).RemindersSent);                          // the new time gets its own reminders
            Assert.Equal(1, await reminders.SendDueAsync(default));
        }
    }

    [Fact]
    public async Task A_failing_provider_is_retried_on_the_next_sweep_and_other_bookings_still_get_theirs()
    {
        await using var env = new Env();
        using (env.Tenants.Use("acme"))
        {
            var r = await env.Practice();
            await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 10), "a", contact: Email with { Recipient = "bad@example.com" }, confirm: true));
            await env.Slate.BookAsync(Env.Req(r, Env.Paris(2026, 3, 17, 11), "b", contact: Email, confirm: true));
        }
        env.Notifications.FailWhen = req => req.Recipient == "bad@example.com";
        env.Time.Now = Env.Paris(2026, 3, 17, 8);
        var reminders = env.Sp.GetRequiredService<ReminderService>();

        Assert.Equal(1, await reminders.SendDueAsync(default));
        Assert.Equal(["pat@example.com"], env.Notifications.Sent.Select(s => s.Request.Recipient));
        env.Notifications.FailWhen = null;
        Assert.Equal(1, await reminders.SendDueAsync(default));                                                // the failed one succeeds now, the sent one is not repeated
        Assert.Equal(["pat@example.com", "bad@example.com"], env.Notifications.Sent.Select(s => s.Request.Recipient));
    }

    [Fact]
    public async Task Reminders_span_tenants_and_run_as_a_metronome_job_and_offsets_are_configurable()
    {
        await using var env = new Env(configure: o => o.ReminderOffsets = [TimeSpan.FromHours(2)]);
        foreach (var tenant in new[] { "acme", "globex" })
            using (env.Tenants.Use(tenant)) await Confirmed(env, Env.Paris(2026, 3, 17, 10));
        env.Time.Now = Env.Paris(2026, 3, 17, 8, 30);

        var metronome = env.Sp.GetRequiredService<IMetronome>();
        Assert.Contains("slate:reminders", (await metronome.ListJobsAsync()).Select(j => j.Name));
        using (env.Tenants.UseSystem()) Assert.NotNull(await metronome.TriggerAsync("slate:reminders"));
        Assert.Equal(["acme", "globex"], env.Notifications.Sent.Select(s => s.Tenant).Order());                 // each reminder was sent as its own tenant
    }

    [Fact]
    public async Task Invalid_options_fail_validation()
    {
        var s = new ServiceCollection().AddLogging();
        s.AddSlate(o => { o.ReminderOffsets = [TimeSpan.FromHours(-1)]; o.MaxSlotRange = TimeSpan.Zero; });
        var ex = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() => s.BuildServiceProvider().GetRequiredService<Microsoft.Extensions.Options.IOptions<SlateOptions>>().Value);
        Assert.Equal(2, ex.Failures.Count());
        await Task.CompletedTask;
    }
}
