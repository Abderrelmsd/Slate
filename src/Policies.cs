namespace Slate;

public sealed record CancellationContext(Booking Booking, Resource Resource, DateTimeOffset Now, bool ByStaff, bool IsReschedule);

/// <param name="Allowed">False blocks the cancellation (e.g. too close to the start).</param>
/// <param name="FeeFraction">0–1 of the booking price owed for cancelling this late; pricing itself is the product's.</param>
public sealed record CancellationDecision(bool Allowed, decimal FeeFraction = 0, string? Reason = null);

/// <summary>Product-specific cancellation rules. Register with <c>AddSlateCancellationPolicy</c>; a resource picks one by <see cref="Resource.PolicyName"/>.</summary>
public interface ICancellationPolicy
{
    string Name { get; }
    CancellationDecision Evaluate(CancellationContext context);
}

public sealed record NoShowContext(Booking Booking, Resource Resource, DateTimeOffset Now);

/// <param name="BlockFutureBookings">A signal for the product to suspend the customer's booking rights (e.g. after repeated no-shows) — Slate publishes it on the event and does not enforce it.</param>
public sealed record NoShowDecision(decimal FeeFraction = 0, bool BlockFutureBookings = false, string? Reason = null);

public interface INoShowPolicy
{
    string Name { get; }
    NoShowDecision Evaluate(NoShowContext context);
}

/// <summary>
/// Free cancellation until <see cref="FreeUntilBefore"/> before the start; later cancellations cost <see cref="LateFeeFraction"/>;
/// inside <see cref="NoCancelWithin"/> (if set) they're refused. Staff cancellations are always free. Rescheduling follows the same windows.
/// </summary>
public sealed class FreeWindowCancellationPolicy(string name, TimeSpan freeUntilBefore, decimal lateFeeFraction = 0, TimeSpan? noCancelWithin = null) : ICancellationPolicy
{
    public string Name => name;
    public TimeSpan FreeUntilBefore { get; } = freeUntilBefore;
    public decimal LateFeeFraction { get; } = lateFeeFraction;
    public TimeSpan? NoCancelWithin { get; } = noCancelWithin;

    public CancellationDecision Evaluate(CancellationContext c)
    {
        if (c.ByStaff) return new CancellationDecision(true);
        var untilStart = c.Booking.Start - c.Now;
        if (NoCancelWithin is { } w && untilStart < w) return new CancellationDecision(false, 0, $"Bookings can't be {(c.IsReschedule ? "rescheduled" : "cancelled")} within {w.TotalHours:0.##} hours of the start.");
        return untilStart >= FreeUntilBefore ? new CancellationDecision(true) : new CancellationDecision(true, LateFeeFraction, $"Late {(c.IsReschedule ? "reschedule" : "cancellation")}: less than {FreeUntilBefore.TotalHours:0.##} hours' notice.");
    }
}

/// <summary>A flat fee for no-shows, optionally blocking the customer from booking again.</summary>
public sealed class FlatNoShowPolicy(string name, decimal feeFraction, bool blockFutureBookings = false) : INoShowPolicy
{
    public string Name => name;
    public NoShowDecision Evaluate(NoShowContext c) => new(feeFraction, blockFutureBookings, "No-show.");
}

/// <summary>Used when a resource names no policy: free cancellation until 24 hours before, no no-show fee.</summary>
internal static class DefaultPolicies
{
    public static readonly ICancellationPolicy Cancellation = new FreeWindowCancellationPolicy("default", TimeSpan.FromHours(24));
    public static readonly INoShowPolicy NoShow = new FlatNoShowPolicy("default", 0);
}
