using System.Text;
using GuildStash.Core;
using GuildStash.Core.Analysis;
using GuildStash.Core.Import;
using GuildStash.Core.Storage;

namespace GuildStash.Tests;

[Collection("Loc")]
public sealed class CoreTests : IDisposable
{
    private const string G = "1152921504607303940";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gs_" + Guid.NewGuid().ToString("N"));
    public CoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static ImportOptions Opt => new(G, "Dawn");
    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private const string Csv = "Date,Account,League,Stash,Item,Quantity,Action,X,Y\n" +
        "2026-12-01 10:00:00,Alice#1234,Dawn,Currency,Divine Orb,10,added,1,2\n" +
        "2026-12-01 10:05:00,Bob#1111,Dawn,Currency,Divine Orb,4,removed,1,2\n" +
        "2026-12-01 10:05:00,Bob#1111,Dawn,Currency,Divine Orb,4,removed,1,2\n";   // genuine identical duplicate

    [Fact]
    public void Parses_header_driven_with_semicolon_bom_and_polish_dates()
    {
        var text = "﻿Data;Konto;Liga;Zakładka;Przedmiot;Ilość;Akcja\n01.12.2026 13:45:10;Żaneta#1;Dawn;Waluta;Chaos Orb;1,500;Dodano\n";
        var (ops, _, w) = ExportParser.Parse(B(text), "x.csv", Opt);
        var o = Assert.Single(ops);
        Assert.Equal("Żaneta#1", o.Account); Assert.Equal(1500, o.Quantity); Assert.Equal(OpAction.Added, o.Action);
        Assert.Equal(new DateTime(2026, 12, 1, 13, 45, 10, DateTimeKind.Utc), o.TimeUtc); Assert.True(o.HasExactTime);
    }

    [Fact]
    public void Missing_columns_are_null_not_invented_and_unknown_format_fails()
    {
        var (ops, _, w) = ExportParser.Parse(B("Account,Item,Action\nA,Mirror,removed\n"), "x.csv", Opt);
        Assert.Null(ops[0].TimeUtc); Assert.Null(ops[0].Quantity); Assert.Null(ops[0].X);
        Assert.Contains(w, x => x.Contains("ilości")); Assert.Contains(w, x => x.Contains("daty"));
        Assert.Throws<ImportException>(() => ExportParser.Parse(B("foo,bar\n1,2\n"), "x.csv", Opt));
    }

    [Fact]
    public void Quantity_suffix_and_date_order_detection()
    {
        Assert.Equal((27200L, true), ValueParsers.ParseQuantity("27.2K"));
        Assert.Equal((1234L, false), ValueParsers.ParseQuantity("1,234"));
        var us = new DateParser(["12/25/2026 10:00", "01/02/2026"], TimeSpan.Zero);
        Assert.False(us.DayFirst);
        Assert.Equal(new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc), us.Parse("12/25/2026 10:00").Utc);
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), new DateParser(["25.01.2026"], TimeSpan.Zero).Parse("01.12.2026").Utc);
        Assert.False(new DateParser(["25.01.2026"], TimeSpan.Zero).Parse("01.12.2026").Exact);
    }

    [Fact]
    public void Dedup_keeps_real_duplicates_and_ignores_overlapping_reimport()
    {
        using var db = new GuildDb(Path.Combine(_dir, "a.db"));
        var svc = new ImportService(db);
        var f1 = Path.Combine(_dir, "1.csv"); File.WriteAllText(f1, Csv);
        var r1 = svc.ImportFile(f1, Opt);
        Assert.Equal(3, r1.RowsInserted);                       // two identical removals both kept
        var r2 = svc.ImportFile(f1, Opt);
        Assert.Equal(0, r2.RowsInserted);                       // same export again
        var f2 = Path.Combine(_dir, "2.csv");                   // overlapping export + one new row
        File.WriteAllText(f2, Csv + "2026-12-02 09:00:00,Alice#1234,Dawn,Currency,Chaos Orb,50,added,3,3\n");
        var r3 = svc.ImportFile(f2, Opt);
        Assert.Equal(1, r3.RowsInserted);
        Assert.Equal(4, db.Load(G).Count);
    }

    [Fact]
    public void Data_persists_and_is_separated_by_guild_and_league()
    {
        var path = Path.Combine(_dir, "p.db");
        var f = Path.Combine(_dir, "1.csv"); File.WriteAllText(f, Csv);
        using (var db = new GuildDb(path)) { new ImportService(db).ImportFile(f, Opt); new ImportService(db).ImportFile(f, new("999", "Standard")); }
        using var db2 = new GuildDb(path);
        Assert.Equal(3, db2.Load(G).Count); Assert.Equal(3, db2.Load("999").Count);
        Assert.Equal(["Dawn"], db2.Leagues(G));   // (ordered by latest activity) Assert.Empty(db2.Load(G, "Standard"));
    }

    private static List<FlowOp> Flowed(string csv)
    {
        var (ops, _, _) = ExportParser.Parse(B(csv), "x.csv", Opt);
        for (int i = 0; i < ops.Count; i++) ops[i].Key = "k" + i;
        return FlowOp.Build(ops, FlowAnalyzer.Analyze(ops, TimeSpan.FromSeconds(120)));
    }

    [Fact]
    public void Units_balances_use_stack_size_and_count_unprefixed_entries_as_one()
    {
        var v = Flowed("Date,Id,League,Account,Action,Stash,Item,X,Y\n" +
            "2026-12-01T10:00:00Z,1,L,Alice,added,S,\"20\u00D7 Chaos Orb\",1,1\n" +
            "2026-12-01T10:01:00Z,2,L,Alice,added,S,Sword,2,2\n" +
            "2026-12-02T10:00:00Z,3,L,Bob,removed,S,\"20\u00D7 Chaos Orb\",1,1\n" +
            "2026-12-02T10:01:00Z,4,L,Bob,modified,S,\"10\u00D7 Divine Orb\",3,3\n");
        var s = StatsCalculator.Compute(v).ToDictionary(x => x.Account);
        Assert.Equal(21, s["Alice"].AddUnits); Assert.Equal(2, s["Alice"].AddOps);
        Assert.Equal(20, s["Bob"].RemoveUnits); Assert.Equal(-20, s["Bob"].Balance);
        Assert.Equal(1, s["Bob"].ModifyOps);                    // modified is not counted as add/remove
        Assert.Equal(20, s["Bob"].TookOthersUnits);             // Alice's stack
        var pi = StatsCalculator.ByPlayerAndItem(v);
        Assert.Contains(pi, r => r.Account == "Bob" && r.Item == "Chaos Orb" && r.RemoveUnits == 20 && r.Net == -20);
        Assert.Equal(20, s["Alice"].TopAdded[0].Units);
    }

    [Fact]
    public void Ranges_and_filtering()
    {
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var r = TimeRange.Resolve(RangeKind.Yesterday, now, TimeZoneInfo.Utc);
        Assert.True(r.Contains(new GuildOp { TimeUtc = new DateTime(2026, 12, 9, 23, 0, 0, DateTimeKind.Utc) }));
        Assert.False(r.Contains(new GuildOp { TimeUtc = now }));
        Assert.False(r.Contains(new GuildOp { TimeUtc = null }));
        Assert.True(TimeRange.Resolve(RangeKind.AllLeague, now, TimeZoneInfo.Utc).Contains(new GuildOp { TimeUtc = null }));
        Assert.True(TimeRange.Resolve(RangeKind.Last7Days, now, TimeZoneInfo.Utc).Contains(new GuildOp { TimeUtc = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc) }));
        Assert.Equal(new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc), TimeRange.Resolve(RangeKind.Custom, now, TimeZoneInfo.Utc, new DateTime(2026, 12, 10), new DateTime(2026, 12, 10)).FromUtc);
    }

    [Fact]
    public void Alerts_are_configurable_and_burst_needs_exact_time()
    {
        var sb = new StringBuilder("Date,Account,Item,Quantity,Action\n");
        for (int i = 0; i < 6; i++) sb.AppendLine($"2026-12-01 10:0{i}:00,Bob,Chaos Orb,100,removed");
        sb.AppendLine("2026-12-01 11:00:00,Bob,Chaos Orb,900,removed");
        var th = new AlertThresholds { BurstOps = 5, BurstMinutes = 10, LargeStackRemoveUnits = 500, MassRemoveOpsPerDay = 7, TakeMinUnits = 10, TakeToGiveRatio = 2 };
        var found = AlertEngine.Detect(Flowed(sb.ToString()), th, TimeZoneInfo.Local);
        Assert.All(found, a => Assert.True(a.WhenUtc == null || a.WhenUtc.Value.Kind == DateTimeKind.Utc));   // regression: day alerts must carry a UTC timestamp
        var kinds = found.Select(a => a.Kind).ToHashSet();
        Assert.Contains(AlertKind.ActivityBurst, kinds); Assert.Contains(AlertKind.LargeStackRemoval, kinds);
        Assert.Contains(AlertKind.MassRemoval, kinds); Assert.Contains(AlertKind.HighTakeRatio, kinds);
        var high = new AlertThresholds { BurstOps = 100, LargeStackRemoveUnits = 100000, MassRemoveOpsPerDay = 1000, TakeMinUnits = 10000 };
        Assert.Empty(AlertEngine.Detect(Flowed(sb.ToString()), high, TimeZoneInfo.Utc));
        var dateOnly = Flowed("Date,Account,Item,Quantity,Action\n" + string.Concat(Enumerable.Repeat("01.12.2026,Bob,Chaos Orb,1,removed\n", 20)));
        Assert.DoesNotContain(AlertEngine.Detect(dateOnly, new AlertThresholds { BurstOps = 5, MassRemoveOpsPerDay = 1000, TakeMinUnits = 1000 }, TimeZoneInfo.Utc), a => a.Kind == AlertKind.ActivityBurst);
    }

    [Fact]
    public void Reviews_persist_and_rankings_and_reports_work()
    {
        using var db = new GuildDb(Path.Combine(_dir, "r.db"));
        db.SetReview("k1", true, "ok"); db.SetReview("k1", true, "zmieniona");
        Assert.Equal("zmieniona", db.Reviews()["k1"].Note);
        var v = Flowed(Csv);
        var stats = StatsCalculator.Compute(v);
        Assert.Equal("Alice#1234", Rankings.Build(stats, "added")[0].Account);
        Assert.Equal("Bob#1111", Rankings.Build(stats, "low-balance")[0].Account);
        Assert.Equal("Bob#1111", Rankings.Build(stats, "removed")[0].Account);
        var rep = ReportBuilder.Period("Dzienny", v);
        Assert.Contains("szt.", rep.DiscordText); Assert.StartsWith("account,", rep.Csv);
        Assert.StartsWith("account,item", ReportBuilder.PlayerItemsCsv(StatsCalculator.ByPlayerAndItem(v)));
        Assert.Contains("'=cmd", ReportBuilder.OpsCsv(Flowed("Account,Item,Action\n=cmd,X,added\n")));
    }
}

[Collection("Loc")]
public sealed class FlowTests
{
    private const string G = "g";
    private static List<GuildOp> Load(string name = "real-export-sample.csv")
    {
        var (ops, _, _) = ExportParser.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)), name, new ImportOptions(G));
        foreach (var o in ops) o.Key = o.Fingerprint + "#1";
        return ops;
    }

    [Fact]
    public void Real_log_shows_who_took_whose_item()
    {
        var ops = Load(); var flow = FlowAnalyzer.Analyze(ops, TimeSpan.FromSeconds(120));
        // Kraken Finger Unset Ring: Player04 added at 13,13 -> Player05 removed it (someone else's item).
        var yb = ops.Single(o => o.SourceId == "3554300126");
        Assert.Equal(OwnerRelation.Other, flow[yb.Key].Relation); Assert.Equal("Player04#1004", flow[yb.Key].PriorAdd!.Account);
        Assert.True(flow[yb.Key].InternalMove);   // Player05 only moved it to 20,12 (add 23s later)...
        // ...so Player04 taking it from 20,12 is Player04 taking back his own ring, not Player05's.
        var lv = ops.Single(o => o.SourceId == "3554304715");
        Assert.Equal(OwnerRelation.Own, flow[lv.Key].Relation); Assert.Equal("Player04#1004", flow[lv.Key].PriorAdd!.Account);
        // Player02 took back his own belt.
        var own = ops.Single(o => o.SourceId == "3553947241");
        Assert.Equal(OwnerRelation.Own, flow[own.Key].Relation);
        // Removal with no add inside the export -> unknown, never guessed.
        var unk = ops.Single(o => o.SourceId == "3554484586");
        Assert.Equal(OwnerRelation.Unknown, flow[unk.Key].Relation);
    }

    [Fact]
    public void Repositioning_is_detected_as_internal_move_and_excluded_from_balance()
    {
        var ops = Load(); var flow = FlowAnalyzer.Analyze(ops, TimeSpan.FromSeconds(120));
        // Player04: Orb of Annulment added + removed in the same second.
        Assert.True(flow[ops.Single(o => o.SourceId == "3553845061").Key].InternalMove);
        Assert.True(flow[ops.Single(o => o.SourceId == "3553844890").Key].InternalMove);
        // A single genuine deposit is not a move.
        Assert.False(flow[ops.Single(o => o.SourceId == "3554612100").Key].InternalMove);
    }

    [Fact]
    public void Moved_item_keeps_original_depositor()
    {
        var csv = "Date,Id,League,Account,Action,Stash,Item,X,Y\n" +
            "2026-12-01T10:00:00Z,1,L,Alice#1,added,S,Ring,1,1\n" +
            "2026-12-01T11:00:00Z,2,L,Bob#2,removed,S,Ring,1,1\n" +
            "2026-12-01T11:00:01Z,3,L,Bob#2,added,S,Ring,5,5\n" +     // Bob only repositions it
            "2026-12-01T12:00:00Z,4,L,Cy#3,removed,S,Ring,5,5\n";
        var (ops, _, _) = ExportParser.Parse(Encoding.UTF8.GetBytes(csv), "m.csv", new ImportOptions(G));
        foreach (var o in ops) o.Key = "k" + o.SourceId;
        var flow = FlowAnalyzer.Analyze(ops, TimeSpan.FromSeconds(120));
        Assert.True(flow["k2"].InternalMove);
        Assert.Equal("Alice#1", flow["k4"].PriorAdd!.Account);
        Assert.Equal(OwnerRelation.Other, flow["k4"].Relation);
    }
}
