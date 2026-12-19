# Slate

Availability, calendars and bookings for staff, rooms and equipment. Bookings are conflict-free even when many people book at once, correct across daylight-saving changes, governed by pluggable cancellation and no-show policies, and reminded through Signal.

Use it for appointments, room and equipment reservations, classes and anything that needs "which slots are free, and book one".

## Install

```bash
dotnet add package Abderrelmsd.Slate
```

## Quick start

```csharp
services.AddSlate();                                    // plus AddSlateBedrockData(); needs Bedrock, Mesh, Signal, Metronome
services.AddSlateCancellationPolicy(new FreeWindowCancellationPolicy("strict", TimeSpan.FromHours(48), lateFeeFraction: 0.5m, noCancelWithin: TimeSpan.FromHours(4)));
services.AddSlateNoShowPolicy(new FlatNoShowPolicy("strict", feeFraction: 1m, blockFutureBookings: true));

var doctor = await slate.CreateResourceAsync(new ResourceSpec { Name = "Dr Who", TimeZoneId = "Europe/Paris", SlotDuration = TimeSpan.FromMinutes(30), PolicyName = "strict" });
await slate.SetAvailabilityAsync(doctor.Id, [new(Guid.Empty, [Monday, Tuesday], new(9, 0), new(12, 0))]);      // local time
await slate.AddExceptionAsync(doctor.Id, new(Guid.Empty, ExceptionKind.Closed, new(2026, 5, 1), new(2026, 5, 1)) { Reason = "Bank holiday" });

var slots = await slate.GetSlotsAsync(doctor.Id, from, to);
var booking = await slate.BookAsync(new BookingRequest
{
    ResourceId = doctor.Id, Start = slots[0].Start, CustomerRef = "cust-1", IdempotencyKey = requestId,
    Contact = new(NotificationChannelType.Email, "pat@example.com", "fr-FR"),
});                                                            // throws BookingRejectedException (Conflict, OutsideAvailability, ...)
await slate.ConfirmAsync(booking.Id);
var result = await slate.CancelAsync(booking.Id);              // result.Decision.FeeFraction according to the policy
await slate.RescheduleAsync(booking.Id, newStart);
await slate.MarkNoShowAsync(booking.Id);
```

## The model

- A **resource** is a staff member, room or piece of equipment, with an IANA time zone, a capacity, a slot length, buffers before and after, minimum notice, maximum advance booking and a maximum duration.
- **Availability** on the resource: weekly `AvailabilityRule`s plus one-off `AvailabilityException`s. A `Closed` exception removes time; an `Open` exception adds a window, either for whole days or a time range. Overnight hours are expressed as two rules.
- A **booking** has a UTC start and end, a status, a customer reference and an optional contact.

Availability lives on the resource, so a single revision protects rules, exceptions and bookings together.

## Time zones and daylight saving

Rules and exceptions are wall-clock times in the resource's zone, and each date is converted to UTC individually. "09:00" is 08:00Z before the spring change and 07:00Z after it. A time skipped by a DST gap moves forward; an ambiguous time takes its first occurrence. Overlapping or adjacent windows merge.

## Slots are computed, not stored

`GetSlotsAsync` = availability windows, minus exceptions, minus existing bookings (including buffers), at the resource's slot step, honouring capacity, minimum notice and maximum advance. You can request any duration up to `MaxDuration`. Nothing is pre-generated, so a change to the rules applies immediately.

## Conflicts and concurrency

A booking occupies its own span plus the resource's buffers. Conflict detection is capacity-based: it checks the peak number of simultaneous *seats* (the sum of attendees) against `Capacity`. Capacity 1 means no overlap, and a class of ten works through the same code. Back-to-back is not overlap.

Booking is safe under concurrency with an **optimistic lock on the resource**: read the resource at revision *n*, validate against current bookings, then insert the booking and bump the revision only if it is still *n*, in one atomic store step. Losers re-read and re-validate, so a race ends with one booking and a clear "already booked" for the others. Retries include jitter. An `IdempotencyKey` makes a retried request return the original booking, even when the apparent conflict is the caller's own earlier attempt.

One `Validate` covers every path (book and reschedule): active resource, duration, inside availability, notice and advance limits, and capacity. `OverrideRules` (for staff) bypasses hours and notice/advance limits but **never** conflicts or capacity; deciding who may use it is the product's job.

## Cancellation and no-show policies

`ICancellationPolicy` and `INoShowPolicy` are pluggable, registered by name and chosen per resource through `PolicyName`. A built-in default is free until 24 hours before. A policy returns a decision: allowed, a **fee fraction**, a reason, and whether to block future bookings. Slate records the fraction and publishes it; **pricing and enforcement belong to your product** (for example with Coin and Settle). `FreeWindowCancellationPolicy` ships with a free window, a late fee and a hard cut-off, and the same windows govern rescheduling. Staff cancellations are always free.

## Reminders

A Metronome job, `slate:reminders`, runs every minute across tenants. For each confirmed booking with a contact it sends one Signal notification per configured offset (24 hours and 1 hour by default), as the booking's tenant, with a deterministic idempotency key. It uses the Signal template `booking-reminder` with `resourceName`, `startLocal`, `endLocal`, `timeZone`, `hoursBefore` and `bookingId`. After downtime only the most recent overdue offset is sent, so there is no burst; bookings that have already started get none; rescheduling clears the sent markers; and a failed send is retried on the next sweep without blocking other bookings.

## Events

`slate.booking-created`, `slate.booking-confirmed`, `slate.booking-cancelled`, `slate.booking-rescheduled` and `slate.booking-no-show`, so products can bill, notify or block customers.

## Configuration

Section `Slate`.

| Option | Default | Meaning |
|---|---|---|
| `ReminderOffsets` | `24 h, 1 h` | How long before a booking reminders are sent |
| `ReminderTemplateKey` | `booking-reminder` | Signal template used for reminders |
| `MaxSlotRange` | `62 days` | Widest range one slot query may cover |
| `MaxRetries` | `40` | Attempts when concurrent bookings collide |

## Tenancy

Everything is tenant-scoped with RLS and acts on the ambient tenant; all calls fail without one. Only the reminder sweep reads across tenants (system context) and then re-enters each booking's tenant.

## Testing note

EF's InMemory provider does not enforce concurrency tokens, so the same-slot race is tested against the in-memory store; on Postgres the guarantee comes from the atomic `UPDATE ... WHERE rev = n`.

## Depends on

Bedrock, Mesh, Signal, Metronome.
