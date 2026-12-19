namespace GuildStash.Core.Analysis;

public enum RangeKind { Today, Yesterday, Last7Days, Last30Days, AllLeague, Custom }

public sealed record TimeRange(RangeKind Kind, DateTime? FromUtc, DateTime? ToUtc)
{
    public static TimeRange Resolve(RangeKind kind, DateTime nowUtc, TimeZoneInfo tz, DateTime? customFromLocal = null, DateTime? customToLocal = null)
    {
        var localToday = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz).Date;
        DateTime U(DateTime local) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz);
        return kind switch
        {
            RangeKind.Today => new(kind, U(localToday), U(localToday.AddDays(1))),
            RangeKind.Yesterday => new(kind, U(localToday.AddDays(-1)), U(localToday)),
            RangeKind.Last7Days => new(kind, U(localToday.AddDays(-6)), U(localToday.AddDays(1))),
            RangeKind.Last30Days => new(kind, U(localToday.AddDays(-29)), U(localToday.AddDays(1))),
            RangeKind.Custom => new(kind, customFromLocal is { } f ? U(f.Date) : null, customToLocal is { } t ? U(t.Date.AddDays(1)) : null),
            _ => new(kind, null, null),
        };
    }

    /// <summary>Rows without a timestamp only appear in the unbounded view - they cannot be placed in a window.</summary>
    public bool Contains(GuildOp o) =>
        (FromUtc == null && ToUtc == null) || (o.TimeUtc is { } t && (FromUtc == null || t >= FromUtc) && (ToUtc == null || t < ToUtc));
}

/// <summary>A log row plus its reconstructed flow context (internal move / whose item was taken).</summary>
public sealed record FlowOp(GuildOp Op, FlowInfo? Flow = null)
{
    /// <summary>
    /// Units moved by this row: the explicit "N×" stack size, else 1. The log prints a count only for stacks, so an entry
    /// without one is a single item; <see cref="GuildOp.Quantity"/> stays null so the assumption remains visible.
    /// </summary>
    public long Units => Op.Quantity ?? 1;
    public bool UnitsAssumed => Op.Quantity == null;

    public static List<FlowOp> Build(IEnumerable<GuildOp> ops, IReadOnlyDictionary<string, FlowInfo> flow) =>
        ops.Select(o => new FlowOp(o, flow.GetValueOrDefault(o.Key))).ToList();
}

public sealed record ItemTotal(string Item, int Ops, long Units);

public sealed class MemberStats
{
    public string Account { get; init; } = "";
    public int AddOps, RemoveOps, ModifyOps, MoveOps;
    public long AddUnits, RemoveUnits;
    public int TookOthersOps, TookOwnOps, TookUnknownOps;     // removals split by whose item they were
    public long TookOthersUnits;
    public int AssumedUnitOps;                                 // rows without a count in the log, counted as 1 piece: sums are a lower bound
    public DateTime? LastActivityUtc;
    public List<ItemTotal> TopAdded { get; init; } = [];
    public List<ItemTotal> TopRemoved { get; init; } = [];
    public List<FlowOp> Ops { get; init; } = [];
    public long Balance => AddUnits - RemoveUnits;             // put in minus taken out, in items
    public int TotalOps => AddOps + RemoveOps + ModifyOps;
}

public sealed record PlayerItemRow(string Account, string Item, int AddOps, int RemoveOps, long AddUnits, long RemoveUnits)
{
    public long Net => AddUnits - RemoveUnits;
}

public static class StatsCalculator
{
    public static List<MemberStats> Compute(IEnumerable<FlowOp> ops, int topN = 5)
    {
        var result = new List<MemberStats>();
        foreach (var g in ops.GroupBy(o => o.Op.Account, StringComparer.OrdinalIgnoreCase))
        {
            var s = new MemberStats { Account = g.First().Op.Account };
            foreach (var v in g)
            {
                var o = v.Op; s.Ops.Add(v);
                if (v.UnitsAssumed && o.Action != OpAction.Modified) s.AssumedUnitOps++;
                if (o.TimeUtc is { } t && (s.LastActivityUtc == null || t > s.LastActivityUtc)) s.LastActivityUtc = t;
                if (v.Flow?.InternalMove == true) s.MoveOps++;
                switch (o.Action)
                {
                    case OpAction.Added: s.AddOps++; s.AddUnits += v.Units; break;
                    case OpAction.Modified: s.ModifyOps++; break;
                    case OpAction.Removed:
                        s.RemoveOps++; s.RemoveUnits += v.Units;
                        switch (v.Flow?.Relation)
                        {
                            case OwnerRelation.Other: s.TookOthersOps++; s.TookOthersUnits += v.Units; break;
                            case OwnerRelation.Own: s.TookOwnOps++; break;
                            default: s.TookUnknownOps++; break;
                        }
                        break;
                }
            }
            s.TopAdded.AddRange(Top(g, OpAction.Added, topN));
            s.TopRemoved.AddRange(Top(g, OpAction.Removed, topN));
            result.Add(s);
        }
        return result;
    }

    private static IEnumerable<ItemTotal> Top(IEnumerable<FlowOp> g, OpAction a, int n) =>
        g.Where(v => v.Op.Action == a).GroupBy(v => v.Op.Item, StringComparer.OrdinalIgnoreCase)
         .Select(x => new ItemTotal(x.First().Op.Item, x.Count(), x.Sum(v => v.Units)))
         .OrderByDescending(i => i.Units).ThenBy(i => i.Item).Take(n);

    /// <summary>"Who put in / took out how much of what" - the core admin view.</summary>
    public static List<PlayerItemRow> ByPlayerAndItem(IEnumerable<FlowOp> ops) =>
        ops.Where(o => o.Op.Action is OpAction.Added or OpAction.Removed)
           .GroupBy(o => (Acc: o.Op.Account.ToLowerInvariant(), Item: o.Op.Item.ToLowerInvariant()))
           .Select(g => new PlayerItemRow(g.First().Op.Account, g.First().Op.Item,
               g.Count(o => o.Op.Action == OpAction.Added), g.Count(o => o.Op.Action == OpAction.Removed),
               g.Where(o => o.Op.Action == OpAction.Added).Sum(o => o.Units), g.Where(o => o.Op.Action == OpAction.Removed).Sum(o => o.Units)))
           .OrderByDescending(r => r.RemoveUnits + r.AddUnits).ToList();
}

public sealed record RankingEntry(string Account, double Score, string Display);

public static class Rankings
{
    public static IReadOnlyList<RankingEntry> Build(IReadOnlyList<MemberStats> m, string kind, int top = 10) => (kind switch
    {
        "added" => Rank(m, s => s.AddUnits, s => s.AddUnits > 0, "{0:0} szt."),
        "removed" => Rank(m, s => s.RemoveUnits, s => s.RemoveUnits > 0, "{0:0} szt."),
        "top-balance" => Rank(m, s => s.Balance, s => s.Balance > 0, "{0:+0;-0} szt."),
        "low-balance" => Rank(m, s => -s.Balance, s => s.Balance < 0, "{0:+0;-0} szt.", negate: true),
        "took-others" => Rank(m, s => s.TookOthersUnits, s => s.TookOthersUnits > 0, "{0:0} szt. cudzych"),
        "activity" => Rank(m, s => s.TotalOps, s => s.TotalOps > 0, "{0:0} op."),
        _ => throw new ArgumentException("Unknown ranking: " + kind),
    }).Take(top).ToList();

    private static IEnumerable<RankingEntry> Rank(IReadOnlyList<MemberStats> m, Func<MemberStats, double> score, Func<MemberStats, bool> filter, string fmt, bool negate = false) =>
        m.Where(filter).OrderByDescending(score).ThenBy(s => s.Account, StringComparer.OrdinalIgnoreCase)
         .Select(s => new RankingEntry(s.Account, score(s), string.Format(Loc.T(fmt), negate ? -score(s) : score(s))));
}

public sealed class AlertThresholds
{
    public int MassRemoveOpsPerDay { get; set; } = 60;       // removals by one account in one local day
    public long LargeStackRemoveUnits { get; set; } = 500;    // one removal of a stack this big (currency etc.)
    public int TookOthersPerDay { get; set; } = 40;           // removals of other players' items per day
    public int BurstOps { get; set; } = 25;
    public int BurstMinutes { get; set; } = 10;
    public double TakeToGiveRatio { get; set; } = 3.0;       // removed units vs added units
    public long TakeMinUnits { get; set; } = 50;

    /// <summary>Same rules with every limit multiplied - used for players who legitimately move a lot (e.g. officers).</summary>
    public AlertThresholds Scaled(double factor) => new()
    {
        MassRemoveOpsPerDay = (int)Math.Ceiling(MassRemoveOpsPerDay * factor), LargeStackRemoveUnits = (long)Math.Ceiling(LargeStackRemoveUnits * factor),
        TookOthersPerDay = (int)Math.Ceiling(TookOthersPerDay * factor), BurstOps = (int)Math.Ceiling(BurstOps * factor), BurstMinutes = BurstMinutes,
        TakeToGiveRatio = TakeToGiveRatio * factor, TakeMinUnits = (long)Math.Ceiling(TakeMinUnits * factor),
    };
}

public enum AlertMode { Normal, Relaxed, Muted }

/// <summary>Admin-defined note about a player: a free-text label and how strictly alerts treat them. Muting can expire.</summary>
public sealed class PlayerRule
{
    public string Label { get; set; } = "";
    public AlertMode Mode { get; set; } = AlertMode.Normal;
    public string MutedUntil { get; set; } = "";            // yyyy-MM-dd (local date, inclusive); empty = until changed

    public bool IsMuted(DateTime localToday) =>
        Mode == AlertMode.Muted && (MutedUntil.Length == 0 || !DateTime.TryParse(MutedUntil, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var u) || localToday.Date <= u.Date);
    public bool IsEmpty => Label.Length == 0 && Mode == AlertMode.Normal;
}

public enum AlertKind { MassRemoval, LargeStackRemoval, TookOthersMass, ActivityBurst, HighTakeRatio }

/// <summary>A flag for manual review only - never an accusation. Source operations are listed in <see cref="OpKeys"/>.</summary>
public sealed record Alert(string Id, AlertKind Kind, string Account, string Description, IReadOnlyList<string> OpKeys, DateTime? WhenUtc);

public static class AlertEngine
{
    public const double RelaxedFactor = 3;

    /// <summary>Alerts after applying per-player rules: muted players produce none, relaxed players are checked against higher limits.</summary>
    public static List<Alert> Detect(IReadOnlyList<FlowOp> ops, AlertThresholds th, TimeZoneInfo tz, IReadOnlyDictionary<string, PlayerRule> rules, DateTime nowUtc)
    {
        if (rules.Count == 0) return Detect(ops, th, tz);
        var today = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz).Date;
        PlayerRule? Rule(string acc) => rules.GetValueOrDefault(acc.ToLowerInvariant());
        var special = ops.Select(o => o.Op.Account).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(a => Rule(a) is { } r && (r.Mode == AlertMode.Relaxed || r.IsMuted(today))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = Detect(ops.Where(o => !special.Contains(o.Op.Account)).ToList(), th, tz);
        var relaxed = special.Where(a => Rule(a)!.Mode == AlertMode.Relaxed).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (relaxed.Count > 0) result.AddRange(Detect(ops.Where(o => relaxed.Contains(o.Op.Account)).ToList(), th.Scaled(RelaxedFactor), tz));
        return result.OrderByDescending(a => a.WhenUtc).ToList();
    }

    public static List<Alert> Detect(IReadOnlyList<FlowOp> ops, AlertThresholds th, TimeZoneInfo tz)
    {
        var alerts = new List<Alert>();
        foreach (var acc in ops.GroupBy(o => o.Op.Account, StringComparer.OrdinalIgnoreCase))
        {
            var removed = acc.Where(o => o.Op.Action == OpAction.Removed).ToList();
            string name = acc.First().Op.Account;

            foreach (var day in removed.Where(o => o.Op.TimeUtc != null).GroupBy(o => TimeZoneInfo.ConvertTimeFromUtc(o.Op.TimeUtc!.Value, tz).Date))
            {
                if (day.Count() >= th.MassRemoveOpsPerDay)
                    alerts.Add(Make(AlertKind.MassRemoval, name, Loc.F("{0} operacji zabrania ({1} szt.) w dniu {2:yyyy-MM-dd}", day.Count(), day.Sum(d => d.Units), day.Key), day.Select(d => d.Op), day.Min(d => d.Op.TimeUtc)));
                var others = day.Where(d => d.Flow?.Relation == OwnerRelation.Other).ToList();
                if (others.Count >= th.TookOthersPerDay)
                    alerts.Add(Make(AlertKind.TookOthersMass, name, Loc.F("{0} zabranych cudzych przedmiotów ({1} szt.) w dniu {2:yyyy-MM-dd}", others.Count, others.Sum(d => d.Units), day.Key), others.Select(d => d.Op), others.Min(d => d.Op.TimeUtc)));
            }

            foreach (var v in removed.Where(o => o.Op.Quantity >= th.LargeStackRemoveUnits))
                alerts.Add(Make(AlertKind.LargeStackRemoval, name, Loc.F("Zabrano {0}× {1}", v.Op.Quantity, v.Op.Item) + (v.Op.QuantityApprox ? Loc.T(" (ilość przybliżona)") : ""), [v.Op], v.Op.TimeUtc));

            var exact = acc.Where(o => o.Op.HasExactTime && o.Op.TimeUtc != null && o.Op.Action != OpAction.Modified).OrderBy(o => o.Op.TimeUtc).ToList();
            int lo = 0; DateTime? lastBurstEnd = null;
            for (int hi = 0; hi < exact.Count; hi++)
            {
                while (exact[hi].Op.TimeUtc - exact[lo].Op.TimeUtc > TimeSpan.FromMinutes(th.BurstMinutes)) lo++;
                if (hi - lo + 1 >= th.BurstOps && (lastBurstEnd == null || exact[lo].Op.TimeUtc > lastBurstEnd))
                {
                    var win = exact.Skip(lo).Take(hi - lo + 1).Select(e => e.Op).ToList();
                    alerts.Add(Make(AlertKind.ActivityBurst, name, Loc.F("{0} operacji w {1} min", win.Count, th.BurstMinutes), win, win[0].TimeUtc));
                    lastBurstEnd = win[^1].TimeUtc;
                }
            }
        }
        foreach (var m in StatsCalculator.Compute(ops, 0))
            if (m.RemoveUnits >= th.TakeMinUnits && m.RemoveUnits > th.TakeToGiveRatio * Math.Max(m.AddUnits, 1))
                alerts.Add(Make(AlertKind.HighTakeRatio, m.Account, Loc.F("Zabrano {0} szt., dodano {1} szt.", m.RemoveUnits, m.AddUnits),
                    m.Ops.Where(o => o.Op.Action == OpAction.Removed).Select(o => o.Op), null));
        return alerts.OrderByDescending(a => a.WhenUtc).ToList();
    }

    private static Alert Make(AlertKind k, string acc, string desc, IEnumerable<GuildOp> ops, DateTime? when)
    {
        var keys = ops.Select(o => o.Key).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var id = $"{k}|{acc.ToLowerInvariant()}|{(keys.Count > 0 ? keys[0] : "")}|{keys.Count}";
        return new Alert(id, k, acc, desc, keys, when);
    }
}
