using Microsoft.EntityFrameworkCore;
using Bedrock;
using Slate.Data;

namespace Slate;

/// <summary>Persistence for resources and bookings. Bookings are made under an optimistic lock on the resource's revision, which is what makes conflict detection safe under concurrency.</summary>
public interface ISlateStore
{
    Task AddResourceAsync(Resource resource, CancellationToken ct);
    /// <summary>Saves iff <c>resource.Rev</c> matches; increments it. Otherwise throws <see cref="SlateConflictException"/>.</summary>
    Task SaveResourceAsync(Resource resource, CancellationToken ct);
    Task<Resource?> GetResourceAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<Resource>> ListResourcesAsync(ResourceKind? kind, bool activeOnly, CancellationToken ct);
    Task<bool> DeleteResourceAsync(Guid id, CancellationToken ct);

    /// <summary>Inserts the booking and bumps the resource's revision in one atomic step — but only if the resource is still at <paramref name="expectedResourceRev"/>. False means someone else booked (or changed the resource) in between: re-read and re-validate.</summary>
    Task<bool> TryAddBookingAsync(Booking booking, long expectedResourceRev, CancellationToken ct);
    /// <summary>Saves iff <c>booking.Rev</c> matches. When <paramref name="expectedResourceRev"/> is given the resource revision is checked and bumped too (reschedules).</summary>
    Task<bool> TrySaveBookingAsync(Booking booking, long? expectedResourceRev, CancellationToken ct);
    Task<Booking?> GetBookingAsync(Guid id, CancellationToken ct);
    Task<Booking?> FindBookingByKeyAsync(string idempotencyKey, CancellationToken ct);
    /// <summary>Bookings of the resource whose span intersects [from, to), optionally only active ones.</summary>
    Task<IReadOnlyList<Booking>> ListForResourceAsync(Guid resourceId, DateTimeOffset from, DateTimeOffset to, bool activeOnly, CancellationToken ct);
    Task<IReadOnlyList<Booking>> QueryBookingsAsync(BookingQuery query, CancellationToken ct);
    /// <summary>Cross-tenant: confirmed bookings starting within [from, to), for the reminder sweep.</summary>
    Task<IReadOnlyList<Booking>> ListConfirmedStartingBetweenAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

public sealed class InMemorySlateStore(ITenantContext tenant) : ISlateStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Resource> _resources = [];
    private readonly Dictionary<Guid, Booking> _bookings = [];
    private bool Visible(string tenantId) => tenant.IsSystem || tenantId == tenant.TenantId;

    public Task AddResourceAsync(Resource r, CancellationToken ct) { lock (_gate) _resources[r.Id] = r.Clone(); return Task.CompletedTask; }

    public Task SaveResourceAsync(Resource r, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_resources.TryGetValue(r.Id, out var stored) || !Visible(stored.TenantId)) throw new ResourceNotFoundException(r.Id);
            if (stored.Rev != r.Rev) throw new SlateConflictException($"Resource {r.Id} was modified concurrently.");
            r.Rev++; _resources[r.Id] = r.Clone();
        }
        return Task.CompletedTask;
    }

    public Task<Resource?> GetResourceAsync(Guid id, CancellationToken ct) { lock (_gate) return Task.FromResult(_resources.TryGetValue(id, out var r) && Visible(r.TenantId) ? r.Clone() : null); }

    public Task<IReadOnlyList<Resource>> ListResourcesAsync(ResourceKind? kind, bool activeOnly, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<Resource>>(_resources.Values.Where(r => Visible(r.TenantId) && (kind is null || r.Kind == kind) && (!activeOnly || r.Active)).OrderBy(r => r.Name, StringComparer.Ordinal).Select(r => r.Clone()).ToList());
    }

    public Task<bool> DeleteResourceAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_resources.TryGetValue(id, out var r) || !Visible(r.TenantId)) return Task.FromResult(false);
            _resources.Remove(id);
            foreach (var b in _bookings.Values.Where(b => b.ResourceId == id).ToList()) _bookings.Remove(b.Id);
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryAddBookingAsync(Booking b, long expectedResourceRev, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_resources.TryGetValue(b.ResourceId, out var r) || !Visible(r.TenantId)) throw new ResourceNotFoundException(b.ResourceId);
            if (r.Rev != expectedResourceRev) return Task.FromResult(false);
            if (b.IdempotencyKey is not null && _bookings.Values.Any(x => x.TenantId == b.TenantId && x.IdempotencyKey == b.IdempotencyKey)) throw new SlateConflictException($"Idempotency key '{b.IdempotencyKey}' is already used.");
            r.Rev++;
            _bookings[b.Id] = b.Clone();
            return Task.FromResult(true);
        }
    }

    public Task<bool> TrySaveBookingAsync(Booking b, long? expectedResourceRev, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_bookings.TryGetValue(b.Id, out var stored) || !Visible(stored.TenantId)) throw new BookingNotFoundException(b.Id);
            if (stored.Rev != b.Rev) return Task.FromResult(false);
            if (expectedResourceRev is { } exp)
            {
                var r = _resources[b.ResourceId];
                if (r.Rev != exp) return Task.FromResult(false);
                r.Rev++;
            }
            b.Rev++; _bookings[b.Id] = b.Clone();
            return Task.FromResult(true);
        }
    }

    public Task<Booking?> GetBookingAsync(Guid id, CancellationToken ct) { lock (_gate) return Task.FromResult(_bookings.TryGetValue(id, out var b) && Visible(b.TenantId) ? b.Clone() : null); }
    public Task<Booking?> FindBookingByKeyAsync(string key, CancellationToken ct) { lock (_gate) return Task.FromResult(_bookings.Values.FirstOrDefault(b => Visible(b.TenantId) && b.IdempotencyKey == key)?.Clone()); }

    public Task<IReadOnlyList<Booking>> ListForResourceAsync(Guid resourceId, DateTimeOffset from, DateTimeOffset to, bool activeOnly, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<Booking>>(_bookings.Values.Where(b => Visible(b.TenantId) && b.ResourceId == resourceId && b.Start < to && b.End > from && (!activeOnly || b.IsActive)).OrderBy(b => b.Start).Select(b => b.Clone()).ToList());
    }

    public Task<IReadOnlyList<Booking>> QueryBookingsAsync(BookingQuery q, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<Booking>>(_bookings.Values.Where(b => Visible(b.TenantId) && (q.ResourceId is null || b.ResourceId == q.ResourceId) && (q.CustomerRef is null || b.CustomerRef == q.CustomerRef)
                && (q.From is null || b.End > q.From) && (q.To is null || b.Start < q.To) && (q.Status is null || b.Status == q.Status)).OrderBy(b => b.Start).Take(q.Take).Select(b => b.Clone()).ToList());
    }

    public Task<IReadOnlyList<Booking>> ListConfirmedStartingBetweenAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<Booking>>(_bookings.Values.Where(b => b.Status == BookingStatus.Confirmed && b.Start >= from && b.Start < to).OrderBy(b => b.Start).Select(b => b.Clone()).ToList());
    }
}

public sealed class EfSlateStore(ISlateDbFactory dbs) : ISlateStore
{
    public async Task AddResourceAsync(Resource r, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        var row = new ResourceRow(); RowMapping.Fill(row, r);
        db.Resources.Add(row);
        await db.SaveChangesAsync(ct);
    }

    public async Task SaveResourceAsync(Resource r, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        var row = await db.Resources.FirstOrDefaultAsync(x => x.Id == r.Id, ct) ?? throw new ResourceNotFoundException(r.Id);
        if (row.Rev != r.Rev) throw new SlateConflictException($"Resource {r.Id} was modified concurrently.");
        RowMapping.Fill(row, r); row.Rev = r.Rev + 1;
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateConcurrencyException) { throw new SlateConflictException($"Resource {r.Id} was modified concurrently."); }
        r.Rev = row.Rev;
    }

    public async Task<Resource?> GetResourceAsync(Guid id, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        return await db.Resources.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) is { } r ? RowMapping.ToResource(r) : null;
    }

    public async Task<IReadOnlyList<Resource>> ListResourcesAsync(ResourceKind? kind, bool activeOnly, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        var q = db.Resources.AsNoTracking();
        if (kind is not null) q = q.Where(r => r.Kind == kind);
        if (activeOnly) q = q.Where(r => r.Active);
        return (await q.OrderBy(r => r.Name).ToListAsync(ct)).Select(RowMapping.ToResource).ToList();
    }

    public async Task<bool> DeleteResourceAsync(Guid id, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        var row = await db.Resources.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return false;
        db.Bookings.RemoveRange(await db.Bookings.Where(b => b.ResourceId == id).ToListAsync(ct));
        db.Resources.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> TryAddBookingAsync(Booking b, long expectedResourceRev, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        var resource = await db.Resources.FirstOrDefaultAsync(x => x.Id == b.ResourceId, ct) ?? throw new ResourceNotFoundException(b.ResourceId);
        if (resource.Rev != expectedResourceRev) return false;
        if (b.IdempotencyKey is not null && await db.Bookings.AnyAsync(x => x.IdempotencyKey == b.IdempotencyKey, ct)) throw new SlateConflictException($"Idempotency key '{b.IdempotencyKey}' is already used.");
        resource.Rev++;                                              // the concurrency token: two racing bookings both try to bump it, and only one commit wins
        var row = new BookingRow(); RowMapping.Fill(row, b);
        db.Bookings.Add(row);
        try { await db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateConcurrencyException) { return false; }
    }

    public async Task<bool> TrySaveBookingAsync(Booking b, long? expectedResourceRev, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        var row = await db.Bookings.FirstOrDefaultAsync(x => x.Id == b.Id, ct) ?? throw new BookingNotFoundException(b.Id);
        if (row.Rev != b.Rev) return false;
        if (expectedResourceRev is { } exp)
        {
            var resource = await db.Resources.FirstAsync(x => x.Id == b.ResourceId, ct);
            if (resource.Rev != exp) return false;
            resource.Rev++;
        }
        RowMapping.Fill(row, b); row.Rev = b.Rev + 1;
        try { await db.SaveChangesAsync(ct); b.Rev = row.Rev; return true; }
        catch (DbUpdateConcurrencyException) { return false; }
    }

    public async Task<Booking?> GetBookingAsync(Guid id, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        return await db.Bookings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) is { } r ? RowMapping.ToBooking(r) : null;
    }

    public async Task<Booking?> FindBookingByKeyAsync(string key, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        return await db.Bookings.AsNoTracking().FirstOrDefaultAsync(x => x.IdempotencyKey == key, ct) is { } r ? RowMapping.ToBooking(r) : null;
    }

    public async Task<IReadOnlyList<Booking>> ListForResourceAsync(Guid resourceId, DateTimeOffset from, DateTimeOffset to, bool activeOnly, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        var q = db.Bookings.AsNoTracking().Where(b => b.ResourceId == resourceId && b.Start < to && b.End > from);
        if (activeOnly) q = q.Where(b => b.Status == BookingStatus.Pending || b.Status == BookingStatus.Confirmed);
        return (await q.OrderBy(b => b.Start).ToListAsync(ct)).Select(RowMapping.ToBooking).ToList();
    }

    public async Task<IReadOnlyList<Booking>> QueryBookingsAsync(BookingQuery x, CancellationToken ct)
    {
        await using var db = dbs.CreateTenant();
        var q = db.Bookings.AsNoTracking().AsQueryable();
        if (x.ResourceId is { } rid) q = q.Where(b => b.ResourceId == rid);
        if (x.CustomerRef is { } c) q = q.Where(b => b.CustomerRef == c);
        if (x.From is { } f) q = q.Where(b => b.End > f);
        if (x.To is { } t) q = q.Where(b => b.Start < t);
        if (x.Status is { } s) q = q.Where(b => b.Status == s);
        return (await q.OrderBy(b => b.Start).Take(x.Take).ToListAsync(ct)).Select(RowMapping.ToBooking).ToList();
    }

    public async Task<IReadOnlyList<Booking>> ListConfirmedStartingBetweenAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        await using var db = dbs.CreateSystem();
        return (await db.Bookings.AsNoTracking().Where(b => b.Status == BookingStatus.Confirmed && b.Start >= from && b.Start < to).OrderBy(b => b.Start).ToListAsync(ct)).Select(RowMapping.ToBooking).ToList();
    }
}
