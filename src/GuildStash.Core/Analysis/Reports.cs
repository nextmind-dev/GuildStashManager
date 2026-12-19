using System.Globalization;
using System.Text;

namespace GuildStash.Core.Analysis;

public sealed record Report(string Title, string DiscordText, string Csv);

/// <summary>Reports are produced on demand and copied/saved by the admin; nothing is ever published automatically.</summary>
public static class ReportBuilder
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static Report Period(string title, IReadOnlyList<FlowOp> ops)
    {
        var stats = StatsCalculator.Compute(ops).OrderByDescending(s => s.TotalOps).ToList();
        var sb = new StringBuilder($"**{title}**\n");
        sb.AppendLine(Loc.F("Operacji: {0} | wrzucono {1} szt. ({2} op.), wyciągnięto {3} szt. ({4} op.)", ops.Count, stats.Sum(s => s.AddUnits), stats.Sum(s => s.AddOps), stats.Sum(s => s.RemoveUnits), stats.Sum(s => s.RemoveOps)));
        var assumed = ops.Count(o => o.UnitsAssumed && o.Op.Action != OpAction.Modified);
        if (assumed > 0) sb.AppendLine(Loc.F("ℹ {0} wpisów bez ilości w logu liczono jako 1 szt.", assumed));
        sb.AppendLine("```");
        foreach (var s in stats.Take(15)) sb.AppendLine(Pad(s.Account, 22) + string.Format(" +{0,5} / -{1,5} ", s.AddUnits, s.RemoveUnits) + Loc.F("szt.  (cudzych: {0})", s.TookOthersUnits));
        sb.AppendLine("```");
        return new(title, sb.ToString(), MembersCsv(stats));
    }

    public static Report Member(MemberStats s, string rangeLabel)
    {
        var sb = new StringBuilder(Loc.F("**Raport gracza {0}** ({1})", s.Account, rangeLabel) + "\n");
        sb.AppendLine(Loc.F("Wrzucił: {0} szt. ({1} op.) | Wyciągnął: {2} szt. ({3} op.) | Bilans: {4:+0;-0;0} szt.", s.AddUnits, s.AddOps, s.RemoveUnits, s.RemoveOps, s.Balance));
        sb.AppendLine(Loc.F("Z wyciągniętych: cudzych {0} op. ({1} szt.), własnych {2}, nieznanego pochodzenia {3}", s.TookOthersOps, s.TookOthersUnits, s.TookOwnOps, s.TookUnknownOps));
        sb.AppendLine(Loc.T("Najwięcej wyciągnął: ") + (s.TopRemoved.Count == 0 ? Loc.T("brak") : string.Join(", ", s.TopRemoved.Take(5).Select(i => $"{i.Units}× {i.Item}"))));
        sb.AppendLine(Loc.T("Najwięcej wrzucił: ") + (s.TopAdded.Count == 0 ? Loc.T("brak") : string.Join(", ", s.TopAdded.Take(5).Select(i => $"{i.Units}× {i.Item}"))));
        return new(Loc.F("Gracz {0}", s.Account), sb.ToString(), OpsCsv(s.Ops));
    }

    public static Report Stash(string stash, IReadOnlyList<FlowOp> ops)
    {
        var sel = ops.Where(o => string.Equals(o.Op.Stash, stash, StringComparison.OrdinalIgnoreCase)).ToList();
        return Period(Loc.F("Raport zakładki „{0}”", stash), sel) with { Csv = OpsCsv(sel) };
    }

    public static Report Suspicious(IReadOnlyList<Alert> alerts, IReadOnlyDictionary<string, Storage.Review> reviews)
    {
        var sb = new StringBuilder(Loc.T("**Operacje do ręcznej weryfikacji** (flagi, nie oskarżenia)") + "\n");
        var csv = new StringBuilder("kind,account,when_utc,description,reviewed,note\n");
        foreach (var a in alerts)
        {
            var rv = a.OpKeys.Count > 0 && a.OpKeys.All(k => reviews.TryGetValue(k, out var r) && r.Reviewed);
            var note = a.OpKeys.Select(k => reviews.TryGetValue(k, out var r) ? r.Note : "").FirstOrDefault(n => n.Length > 0) ?? "";
            sb.AppendLine($"{(rv ? "✅" : "❓")} {a.Account}: {a.Description}");
            csv.AppendLine(string.Join(",", Q(a.Kind.ToString()), Q(a.Account), Q(a.WhenUtc?.ToString("u") ?? ""), Q(a.Description), rv ? "yes" : "no", Q(note)));
        }
        if (alerts.Count == 0) sb.AppendLine(Loc.T("Brak flag."));
        return new(Loc.T("Podejrzane operacje"), sb.ToString(), csv.ToString());
    }

    public static string OpsCsv(IEnumerable<FlowOp> ops)
    {
        var sb = new StringBuilder("time_utc,account,league,stash,item,units,quantity_in_log,action,x,y,internal_move,item_owner,owner_account\n");
        foreach (var v in ops.OrderBy(o => o.Op.TimeUtc))
        {
            var o = v.Op;
            sb.AppendLine(string.Join(",", Q(o.TimeUtc?.ToString("yyyy-MM-dd HH:mm:ss", Inv) ?? ""), Q(o.Account), Q(o.League), Q(o.Stash), Q(o.Item),
                v.Units, o.Quantity?.ToString(Inv) ?? "", o.Action, o.X?.ToString(Inv) ?? "", o.Y?.ToString(Inv) ?? "",
                v.Flow?.InternalMove == true ? "yes" : "", o.Action == OpAction.Removed ? v.Flow?.Relation.ToString() ?? "" : "", Q(v.Flow?.PriorAdd?.Account ?? "")));
        }
        return sb.ToString();
    }

    public static string PlayerItemsCsv(IEnumerable<PlayerItemRow> rows)
    {
        var sb = new StringBuilder("account,item,add_ops,remove_ops,added_units,removed_units,net_units\n");
        foreach (var r in rows) sb.AppendLine(string.Join(",", Q(r.Account), Q(r.Item), r.AddOps, r.RemoveOps, r.AddUnits, r.RemoveUnits, r.Net));
        return sb.ToString();
    }

    public static string MembersCsv(IEnumerable<MemberStats> stats)
    {
        var sb = new StringBuilder("account,add_ops,remove_ops,added_units,removed_units,balance_units,took_others_ops,took_own_ops,took_unknown_ops,last_activity_utc\n");
        foreach (var s in stats)
            sb.AppendLine(string.Join(",", Q(s.Account), s.AddOps, s.RemoveOps, s.AddUnits, s.RemoveUnits, s.Balance, s.TookOthersOps, s.TookOwnOps, s.TookUnknownOps, Q(s.LastActivityUtc?.ToString("u") ?? "")));
        return sb.ToString();
    }

    /// <summary>Quote and neutralise spreadsheet formula injection (=,+,-,@) from user-controlled names.</summary>
    private static string Q(string s)
    {
        if (s.Length > 0 && "=+-@".Contains(s[0])) s = "'" + s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    private static string Pad(string s, int n) => s.Length >= n ? s[..n] : s.PadRight(n);
}
