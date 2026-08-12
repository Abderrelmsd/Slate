using System.Text.Json;
using System.Text.Json.Serialization;
using Mesh;
using Signal;

namespace Slate;

public enum ResourceKind { Staff, Room, Equipment }

public enum BookingStatus { Pending = 0, Confirmed = 1, Cancelled = 2, NoShow = 3, Completed = 4 }

/// <summary>Weekly recurring hours in the resource's local time, e.g. Mon–Fri 09:00–12:00 and again 13:00–17:00 (two rules).</summary>
public sealed record AvailabilityRule(Guid Id, IReadOnlyList<DayOfWeek> Days, TimeOnly Start, TimeOnly End)
{
    /// <summary>First and last local date the rule applies (inclusive); null = open-ended.</summary>
    public DateOnly? ValidFrom { get; init; }
    public DateOnly? ValidTo { get; init; }
}

public enum ExceptionKind
{
    /// <summary>Unavailable (holiday, leave, maintenance) — removes availability in the range.</summary>
    Closed,
    /// <summary>Extra availability (a Saturday session) — adds a window on top of the weekly rules.</summary>
    Open,
}

/// <summary>A one-off deviation from the weekly rules, in the resource's local time. Without times it covers the whole date(s).</summary>
public sealed record AvailabilityException(Guid Id, ExceptionKind Kind, DateOnly FromDate, DateOnly ToDate)
{
    public TimeOnly? Start { get; init; }
    public TimeOnly? End { get; init; }
    public string? Reason { get; init; }
}

public sealed class Resource
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string Name { get; set; } = "";
    public ResourceKind Kind { get; set; }
    /// <summary>IANA zone id; availability rules and exceptions are evaluated in it (DST-aware).</summary>
    public string TimeZoneId { get; set; } = "UTC";
    /// <summary>Bookings that may overlap (a class of 10 = capacity 10). Default 1.</summary>
    public int Capacity { get; set; } = 1;
    /// <summary>Default booking length and the step between offered slot starts.</summary>
    public TimeSpan SlotDuration { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan BufferBefore { get; set; }
    public TimeSpan BufferAfter { get; set; }
    public TimeSpan MinNotice { get; set; }
    public TimeSpan? MaxAdvance { get; set; }
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromHours(8);
    /// <summary>Name of the registered cancellation / no-show policies (see <see cref="ICancellationPolicy"/>); null = the defaults.</summary>
    public string? PolicyName { get; set; }
    public bool Active { get; set; } = true;
    public List<AvailabilityRule> Rules { get; set; } = [];
    public List<AvailabilityException> Exceptions { get; set; } = [];
    public long Rev { get; set; }

    public Resource Clone() => new()
    {
        Id = Id, TenantId = TenantId, Name = Name, Kind = Kind, TimeZoneId = TimeZoneId, Capacity = Capacity, SlotDuration = SlotDuration, BufferBefore = BufferBefore, BufferAfter = BufferAfter,
        MinNotice = MinNotice, MaxAdvance = MaxAdvance, MaxDuration = MaxDuration, PolicyName = PolicyName, Active = Active, Rules = [.. Rules], Exceptions = [.. Exceptions], Rev = Rev,
    };
}

/// <summary>Where to send reminders for a booking (via Signal).</summary>
public sealed record BookingContact(NotificationChannelType Channel, string Recipient, string? Locale = null);

public sealed class Booking
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public Guid ResourceId { get; set; }
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset End { get; set; }
    public BookingStatus Status { get; set; }
    /// <summary>Your principal/customer id — opaque to Slate.</summary>
    public string CustomerRef { get; set; } = "";
    public BookingContact? Contact { get; set; }
    public int Attendees { get; set; } = 1;
    public string? Notes { get; set; }
    public string? IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public string? CancelReason { get; set; }
    /// <summary>Fraction of the booking price owed under the cancellation / no-show policy (0–1). Pricing is the product's (Coin/Settle).</summary>
    public decimal FeeFraction { get; set; }
    /// <summary>Reminder offsets already sent (ISO-8601 durations, e.g. <c>PT24H</c>).</summary>
    public List<string> RemindersSent { get; set; } = [];
    public long Rev { get; set; }

    public bool IsActive => Status is BookingStatus.Pending or BookingStatus.Confirmed;
    public Booking Clone() { var c = (Booking)MemberwiseClone(); c.RemindersSent = [.. RemindersSent]; return c; }
}

public sealed record Slot(DateTimeOffset Start, DateTimeOffset End);

public sealed class ResourceSpec
{
    public required string Name { get; init; }
    public ResourceKind Kind { get; init; } = ResourceKind.Staff;
    public string TimeZoneId { get; init; } = "UTC";
    public int Capacity { get; init; } = 1;
    public TimeSpan SlotDuration { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan BufferBefore { get; init; }
    public TimeSpan BufferAfter { get; init; }
    public TimeSpan MinNotice { get; init; }
    public TimeSpan? MaxAdvance { get; init; }
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromHours(8);
    public string? PolicyName { get; init; }
}

public sealed class BookingRequest
{
    public required Guid ResourceId { get; init; }
    public required DateTimeOffset Start { get; init; }
    /// <summary>Default: the resource's slot duration.</summary>
    public TimeSpan? Duration { get; init; }
    public required string CustomerRef { get; init; }
    public BookingContact? Contact { get; init; }
    public int Attendees { get; init; } = 1;
    public string? Notes { get; init; }
    /// <summary>Repeating a request with the same key returns the original booking (retried API calls).</summary>
    public string? IdempotencyKey { get; init; }
    /// <summary>Book as <see cref="BookingStatus.Confirmed"/> instead of Pending (self-service flows that need no approval).</summary>
    public bool Confirm { get; init; }
    /// <summary>Staff override: allow times outside availability, inside notice/advance limits. Conflicts are never overridden. Authorise the caller before setting this.</summary>
    public bool OverrideRules { get; init; }
}

public sealed class BookingQuery
{
    public Guid? ResourceId { get; init; }
    public string? CustomerRef { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public BookingStatus? Status { get; init; }
    public int Take { get; init; } = 100;
}

public sealed class CancelOptions
{
    /// <summary>Cancelled by staff/operator: always allowed and free, whatever the policy says.</summary>
    public bool ByStaff { get; init; }
    public string? Reason { get; init; }
}

public sealed record CancellationResult(Booking Booking, CancellationDecision Decision);

[EventName("slate.booking-created")] public sealed record BookingCreated(Guid BookingId, Guid ResourceId, DateTimeOffset Start, DateTimeOffset End, string CustomerRef, bool Confirmed);
[EventName("slate.booking-confirmed")] public sealed record BookingConfirmed(Guid BookingId, Guid ResourceId);
[EventName("slate.booking-cancelled")] public sealed record BookingCancelled(Guid BookingId, Guid ResourceId, string CustomerRef, decimal FeeFraction, string? Reason, bool ByStaff);
[EventName("slate.booking-rescheduled")] public sealed record BookingRescheduled(Guid BookingId, Guid ResourceId, DateTimeOffset OldStart, DateTimeOffset NewStart);
[EventName("slate.booking-no-show")] public sealed record BookingNoShow(Guid BookingId, Guid ResourceId, string CustomerRef, decimal FeeFraction, bool BlockFutureBookings);

public class SlateException(string message) : Exception(message);
public sealed class ResourceNotFoundException(Guid id) : SlateException($"No resource {id} in this tenant.");
public sealed class BookingNotFoundException(Guid id) : SlateException($"No booking {id} in this tenant.");
/// <summary>The requested time can't be booked.</summary>
public sealed class BookingRejectedException(BookingRejection reason, string message) : SlateException(message) { public BookingRejection Reason { get; } = reason; }
public enum BookingRejection { InvalidTime, ResourceInactive, OutsideAvailability, TooSoon, TooFarAhead, TooLong, Conflict, OverCapacity }
public sealed class CancellationNotAllowedException(CancellationDecision decision) : SlateException(decision.Reason ?? "Cancellation is not allowed by policy.") { public CancellationDecision Decision { get; } = decision; }
public sealed class InvalidBookingStateException(string message) : SlateException(message);
public sealed class SlateConflictException(string message) : SlateException(message);

internal static class SlateJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(), new TimeOnlyConverter(), new DateOnlyConverter() } };

    private sealed class TimeOnlyConverter : JsonConverter<TimeOnly>
    {
        public override TimeOnly Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => TimeOnly.ParseExact(r.GetString()!, "HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        public override void Write(Utf8JsonWriter w, TimeOnly v, JsonSerializerOptions o) => w.WriteStringValue(v.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
    }

    private sealed class DateOnlyConverter : JsonConverter<DateOnly>
    {
        public override DateOnly Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => DateOnly.ParseExact(r.GetString()!, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        public override void Write(Utf8JsonWriter w, DateOnly v, JsonSerializerOptions o) => w.WriteStringValue(v.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }
}
