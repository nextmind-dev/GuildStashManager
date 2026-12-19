namespace GuildStash.Core.Analysis;

/// <summary>Units put in / taken out on one local calendar day.</summary>
public sealed record DayBucket(DateTime Day, long Added, long Removed, int Ops);

/// <summary>Current period next to the period of the same length right before it.</summary>
public sealed record TrendInfo(long AddedNow, long RemovedNow, long AddedBefore, long RemovedBefore, bool HasBaseline);

public static class Timeline
{
    public const int MaxDays = 120;

    /// <summary>
    /// Daily totals over the days that have data, with empty days in between filled so gaps stay visible.
    /// Rows without an exact timestamp are skipped (they cannot be placed on a day); modified entries carry no amount.
    /// </summary>
    public static List<DayBucket> Daily(IEnumerable<FlowOp> ops, TimeZoneInfo tz)
    {
        var byDay = new Dictionary<DateTime, (long a, long r, int n)>();
        foreach (var v in ops)
        {
            if (v.Op.TimeUtc is not { } t || v.Op.Action == OpAction.Modified) continue;
            var d = TimeZoneInfo.ConvertTimeFromUtc(t, tz).Date;
            var cur = byDay.GetValueOrDefault(d);
            byDay[d] = v.Op.Action == OpAction.Added ? (cur.a + v.Units, cur.r, cur.n + 1) : (cur.a, cur.r + v.Units, cur.n + 1);
        }
        if (byDay.Count == 0) return [];
        var last = byDay.Keys.Max(); var first = byDay.Keys.Min();
        if ((last - first).TotalDays >= MaxDays) first = last.AddDays(-(MaxDays - 1));     // keep the chart readable: newest days win
        var list = new List<DayBucket>();
        for (var d = first; d <= last; d = d.AddDays(1))
        {
            var b = byDay.GetValueOrDefault(d); list.Add(new DayBucket(d, b.a, b.r, b.n));
        }
        return list;
    }

    /// <summary>Compares a bounded range with the equally long range before it. Unbounded ranges have no baseline.</summary>
    public static TrendInfo Trend(IReadOnlyList<FlowOp> allOps, TimeRange range, string? account = null)
    {
        static (long a, long r) Sum(IEnumerable<FlowOp> o) =>
            (o.Where(v => v.Op.Action == OpAction.Added).Sum(v => v.Units), o.Where(v => v.Op.Action == OpAction.Removed).Sum(v => v.Units));
        var scope = account == null ? allOps : allOps.Where(o => string.Equals(o.Op.Account, account, StringComparison.OrdinalIgnoreCase)).ToList();
        if (range.FromUtc is not { } from || range.ToUtc is not { } to)
        {
            var all = Sum(scope.Where(v => range.Contains(v.Op))); return new(all.a, all.r, 0, 0, false);
        }
        var len = to - from; var prevFrom = from - len;
        var now = Sum(scope.Where(o => o.Op.TimeUtc is { } t && t >= from && t < to));
        var before = Sum(scope.Where(o => o.Op.TimeUtc is { } t && t >= prevFrom && t < from));
        return new(now.a, now.r, before.a, before.r, true);
    }
}
