namespace Slate;

/// <summary>Pure scheduling maths: availability windows, slots and conflict counting. No I/O.</summary>
internal static class Scheduling
{
    internal readonly record struct Interval(DateTimeOffset Start, DateTimeOffset End)
    {
        public bool Overlaps(Interval o) => Start < o.End && o.Start < End;
    }

    public static TimeZoneInfo Zone(Resource r)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(r.TimeZoneId); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { throw new SlateException($"Unknown time zone '{r.TimeZoneId}'."); }
    }

    /// <summary>Local wall-clock → UTC. A time skipped by a DST jump moves forward past the gap; an ambiguous time takes its first occurrence.</summary>
    public static DateTimeOffset ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>The merged, sorted availability windows (UTC) that intersect [from, to).</summary>
    public static List<Interval> Windows(Resource r, DateTimeOffset from, DateTimeOffset to)
    {
        var zone = Zone(r);
        var firstDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zone).Date).AddDays(-1);
        var lastDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, zone).Date).AddDays(1);
        var windows = new List<Interval>();

        for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
        {
            var dayWindows = new List<Interval>();
            foreach (var rule in r.Rules)
            {
                if (!rule.Days.Contains(day.DayOfWeek) || rule.ValidFrom > day || rule.ValidTo < day || rule.End <= rule.Start) continue;
                dayWindows.Add(new Interval(ToUtc(day, rule.Start, zone), ToUtc(day, rule.End, zone)));
            }
            foreach (var ex in r.Exceptions.Where(e => e.Kind == ExceptionKind.Open && e.FromDate <= day && day <= e.ToDate))
                dayWindows.Add(new Interval(ToUtc(day, ex.Start ?? TimeOnly.MinValue, zone), ex.End is { } end ? ToUtc(day, end, zone) : ToUtc(day.AddDays(1), TimeOnly.MinValue, zone)));

            foreach (var ex in r.Exceptions.Where(e => e.Kind == ExceptionKind.Closed && e.FromDate <= day && day <= e.ToDate))
            {
                var closed = new Interval(ToUtc(day, ex.Start ?? TimeOnly.MinValue, zone), ex.End is { } end ? ToUtc(day, end, zone) : ToUtc(day.AddDays(1), TimeOnly.MinValue, zone));
                dayWindows = [.. dayWindows.SelectMany(w => Subtract(w, closed))];
            }
            windows.AddRange(dayWindows);
        }
        return Merge(windows).Where(w => w.End > from && w.Start < to).ToList();
    }

    private static IEnumerable<Interval> Subtract(Interval w, Interval hole)
    {
        if (!w.Overlaps(hole)) { yield return w; yield break; }
        if (w.Start < hole.Start) yield return new Interval(w.Start, hole.Start);
        if (hole.End < w.End) yield return new Interval(hole.End, w.End);
    }

    private static List<Interval> Merge(List<Interval> all)
    {
        var sorted = all.Where(i => i.End > i.Start).OrderBy(i => i.Start).ToList();
        var merged = new List<Interval>();
        foreach (var i in sorted)
            if (merged.Count > 0 && i.Start <= merged[^1].End) merged[^1] = merged[^1] with { End = i.End > merged[^1].End ? i.End : merged[^1].End };
            else merged.Add(i);
        return merged;
    }

    /// <summary>Is [start, end) entirely inside availability?</summary>
    public static bool Covered(Resource r, DateTimeOffset start, DateTimeOffset end) => Windows(r, start, end).Any(w => w.Start <= start && w.End >= end);

    /// <summary>The time a booking blocks: its span plus the resource's buffers.</summary>
    public static Interval Occupied(Resource r, DateTimeOffset start, DateTimeOffset end) => new(start - r.BufferBefore, end + r.BufferAfter);

    /// <summary>Highest number of seats (sum of attendees) of the given bookings that are simultaneously taken inside <paramref name="candidate"/>.</summary>
    public static int PeakConcurrency(Resource r, IEnumerable<Booking> existing, Interval candidate)
    {
        var events = new List<(DateTimeOffset At, int Delta)>();
        foreach (var b in existing)
        {
            var occ = Occupied(r, b.Start, b.End);
            if (!occ.Overlaps(candidate)) continue;
            events.Add((occ.Start < candidate.Start ? candidate.Start : occ.Start, +Math.Max(1, b.Attendees)));
            events.Add((occ.End > candidate.End ? candidate.End : occ.End, -Math.Max(1, b.Attendees)));
        }
        int current = 0, peak = 0;
        foreach (var (_, delta) in events.OrderBy(e => e.At).ThenBy(e => e.Delta))   // ends before starts at the same instant: back-to-back is not overlap
        {
            current += delta;
            peak = Math.Max(peak, current);
        }
        return peak;
    }

    public static bool HasRoom(Resource r, IEnumerable<Booking> existing, DateTimeOffset start, DateTimeOffset end, int attendees = 1)
        => PeakConcurrency(r, existing, Occupied(r, start, end)) + Math.Max(1, attendees) <= r.Capacity;

    public static List<Slot> Slots(Resource r, IReadOnlyList<Booking> existing, DateTimeOffset from, DateTimeOffset to, TimeSpan duration, DateTimeOffset now)
    {
        var slots = new List<Slot>();
        var earliest = now + r.MinNotice;
        var latest = r.MaxAdvance is { } adv ? now + adv : DateTimeOffset.MaxValue;
        var step = r.SlotDuration > TimeSpan.Zero ? r.SlotDuration : duration;

        foreach (var w in Windows(r, from, to))
            for (var s = w.Start; s + duration <= w.End; s += step)
            {
                var e = s + duration;
                if (s < from || e > to && s >= to) continue;
                if (s >= to || s < earliest || s > latest) continue;
                if (!HasRoom(r, existing, s, e)) continue;
                slots.Add(new Slot(s, e));
            }
        return slots;
    }
}
