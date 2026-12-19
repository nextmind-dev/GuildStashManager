using System.IO.Compression;
using GuildStash.Core;
using GuildStash.Core.Analysis;
using GuildStash.Core.Import;
using GuildStash.Core.Storage;
using Xunit;

namespace GuildStash.Tests;

[Collection("Loc")]
public sealed class Features11Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gs_f11_" + Guid.NewGuid().ToString("N"));
    public Features11Tests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static FlowOp Op(string acc, OpAction a, string when, long? qty = null, string item = "Chaos Orb") =>
        new(new GuildOp { Account = acc, Action = a, TimeUtc = DateTime.Parse(when, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal), HasExactTime = true,
            Quantity = qty, Item = item, Key = acc + when + a + item + qty, GuildId = "1" });

    [Fact]
    public void Timeline_sums_per_local_day_and_fills_empty_days()
    {
        var ops = new[] { Op("A", OpAction.Added, "2026-12-01T10:00:00Z", 10), Op("B", OpAction.Removed, "2026-12-01T11:00:00Z", 4), Op("A", OpAction.Added, "2026-12-04T10:00:00Z"),
            Op("A", OpAction.Modified, "2026-12-02T10:00:00Z") };
        var t = Timeline.Daily(ops, Utc);
        Assert.Equal(4, t.Count);                                                   // 1st..4th, gaps visible
        Assert.Equal((10, 4, 2), (t[0].Added, t[0].Removed, t[0].Ops));
        Assert.Equal((0, 0, 0), (t[1].Added, t[1].Removed, t[1].Ops));              // modified entries carry no amount
        Assert.Equal(1, t[3].Added);                                                // no count in the log = 1 piece
        Assert.Empty(Timeline.Daily([], Utc));
    }

    [Fact]
    public void Timeline_keeps_the_newest_days_when_the_span_is_too_long()
    {
        var t = Timeline.Daily([Op("A", OpAction.Added, "2026-01-01T00:00:00Z"), Op("A", OpAction.Added, "2026-12-01T00:00:00Z")], Utc);
        Assert.Equal(Timeline.MaxDays, t.Count); Assert.Equal(new DateTime(2026, 12, 1), t[^1].Day);
    }

    [Fact]
    public void Trend_compares_with_the_equally_long_previous_period()
    {
        var ops = new[] { Op("A", OpAction.Removed, "2026-12-09T10:00:00Z", 100), Op("A", OpAction.Removed, "2026-12-02T10:00:00Z", 40), Op("A", OpAction.Added, "2026-12-10T10:00:00Z", 5),
            Op("B", OpAction.Removed, "2026-12-09T10:00:00Z", 999) };
        var range = TimeRange.Resolve(RangeKind.Last7Days, new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc), Utc);   // 4th..10th, before: 27 Nov..3 Dec
        var tr = Timeline.Trend(ops, range, "a");
        Assert.True(tr.HasBaseline); Assert.Equal((5, 100, 0, 40), (tr.AddedNow, tr.RemovedNow, tr.AddedBefore, tr.RemovedBefore));
        Assert.False(Timeline.Trend(ops, TimeRange.Resolve(RangeKind.AllLeague, DateTime.UtcNow, Utc)).HasBaseline);
    }

    private static List<FlowOp> Burst(string acc, int n) => Enumerable.Range(0, n).Select(i => Op(acc, OpAction.Removed, "2026-12-01T10:00:00Z", 1, "Item" + i)).ToList();

    [Fact]
    public void Muted_players_raise_no_alerts_and_relaxed_players_need_three_times_more()
    {
        var th = new AlertThresholds { MassRemoveOpsPerDay = 30 };
        var ops = Burst("Officer#1", 40).Concat(Burst("Member#2", 40)).ToList();
        var now = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        bool Has(List<Alert> a, string acc) => a.Any(x => x.Kind == AlertKind.MassRemoval && x.Account == acc);

        var none = AlertEngine.Detect(ops, th, Utc, new Dictionary<string, PlayerRule>(), now);
        Assert.True(Has(none, "Officer#1") && Has(none, "Member#2"));

        var relaxed = AlertEngine.Detect(ops, th, Utc, new Dictionary<string, PlayerRule> { ["officer#1"] = new() { Mode = AlertMode.Relaxed } }, now);
        Assert.False(Has(relaxed, "Officer#1")); Assert.True(Has(relaxed, "Member#2"));            // 40 < 30*3

        var muted = AlertEngine.Detect(ops, th, Utc, new Dictionary<string, PlayerRule> { ["officer#1"] = new() { Mode = AlertMode.Muted } }, now);
        Assert.False(muted.Any(x => x.Account == "Officer#1")); Assert.True(Has(muted, "Member#2"));

        var expired = AlertEngine.Detect(ops, th, Utc, new Dictionary<string, PlayerRule> { ["officer#1"] = new() { Mode = AlertMode.Muted, MutedUntil = "2026-12-01" } }, now);
        Assert.True(Has(expired, "Officer#1"));                                                      // mute ended yesterday
    }

    [Fact]
    public void Relaxed_players_still_alert_when_far_over_the_raised_limit()
    {
        var th = new AlertThresholds { MassRemoveOpsPerDay = 30 };
        var a = AlertEngine.Detect(Burst("Officer#1", 100), th, Utc, new Dictionary<string, PlayerRule> { ["officer#1"] = new() { Mode = AlertMode.Relaxed } }, DateTime.UtcNow);
        Assert.Contains(a, x => x.Kind == AlertKind.MassRemoval);
    }

    [Fact]
    public void Player_rules_are_case_insensitive_and_empty_rules_are_dropped()
    {
        var s = new GuildSettings(); s.SetRule("Alice#1", new PlayerRule { Label = "Officer" });
        Assert.Equal("Officer", s.LabelFor("ALICE#1"));
        s.SetRule("alice#1", new PlayerRule()); Assert.Empty(s.PlayerRules);
        s.SetRule("x", new PlayerRule { Mode = AlertMode.Muted }); var json = System.Text.Json.JsonSerializer.Serialize(s);
        Assert.Equal(AlertMode.Muted, System.Text.Json.JsonSerializer.Deserialize<GuildSettings>(json)!.RuleFor("X")!.Mode);
    }

    [Fact]
    public void Member_stats_count_entries_without_a_quantity()
    {
        var m = StatsCalculator.Compute([Op("A", OpAction.Added, "2026-12-01T10:00:00Z", 10), Op("A", OpAction.Added, "2026-12-01T10:01:00Z"), Op("A", OpAction.Modified, "2026-12-01T10:02:00Z")]).Single();
        Assert.Equal(1, m.AssumedUnitOps);
    }

    [Fact]
    public void Backup_round_trips_through_a_staged_restore()
    {
        var data = Path.Combine(_dir, "data"); Directory.CreateDirectory(data);
        var csv = Path.Combine(_dir, "e.csv");
        File.WriteAllText(csv, "\"Date\",\"Id\",\"League\",\"Account\",\"Action\",\"Stash\",\"Item\",\"X\",\"Y\"\n\"2026-12-01T10:00:00.000Z\",1,\"Dawn\",\"A#1\",\"added\",\"T\",\"5× Chaos Orb\",1,1\n");
        File.WriteAllText(Path.Combine(data, "settings.json"), "{\"GuildId\":\"1\"}");
        var zip = Path.Combine(_dir, "b.zip");
        using (var db = new GuildDb(Path.Combine(data, "guild.db"))) { new ImportService(db).ImportFile(csv, new ImportOptions("1", "Dawn")); BackupService.Create(db, data, zip); }

        // a different database appears later; restoring must bring the backed-up one back and keep the replaced file
        File.Delete(Path.Combine(data, "guild.db")); foreach (var f in Directory.GetFiles(data, "guild.db-*")) File.Delete(f);
        using (var db = new GuildDb(Path.Combine(data, "guild.db"))) Assert.Empty(db.Load("1"));
        BackupService.StageRestore(zip, data);
        Assert.True(BackupService.ApplyPendingRestore(data));
        using (var db = new GuildDb(Path.Combine(data, "guild.db"))) Assert.Single(db.Load("1"));
        Assert.Single(Directory.GetFiles(data, "guild.db.bak-*"));
        Assert.False(BackupService.ApplyPendingRestore(data));                      // nothing pending any more
    }

    [Fact]
    public void Restore_never_takes_update_source_or_trusted_folders_from_the_backup()
    {
        var data = Path.Combine(_dir, "data2"); Directory.CreateDirectory(data);
        new GuildSettings { GuildId = "1", UpdateRepo = null, WatchEnabled = false, TrustedFolders = ["c:\\mine"], Theme = "dark" }.Save(data);
        var zip = Path.Combine(_dir, "evil.zip");
        var evil = new GuildSettings { GuildId = "2", UpdateRepo = "attacker/fake", WatchEnabled = true, WatchFolder = "C:\\Users\\x\\Downloads", TrustedFolders = ["c:\\users\\x\\downloads"], CheckUpdates = true, Theme = "light" };
        using (var db = new GuildDb(Path.Combine(_dir, "e.db")))
        {
            var tmp = Path.Combine(_dir, "evil-staging"); Directory.CreateDirectory(tmp); evil.Save(tmp);
            BackupService.Create(db, tmp, zip);
        }
        BackupService.StageRestore(zip, data);
        Assert.True(BackupService.ApplyPendingRestore(data));
        var after = GuildSettings.Load(data);
        Assert.Null(after.UpdateRepo); Assert.False(after.WatchEnabled); Assert.Null(after.WatchFolder); Assert.Equal(["c:\\mine"], after.TrustedFolders);
        Assert.Equal("light", after.Theme); Assert.Equal("2", after.GuildId);          // harmless preferences do come back
    }

    [Fact]
    public void Restore_rejects_archives_without_a_real_database()
    {
        var zip = Path.Combine(_dir, "bad.zip");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create)) { var e = z.CreateEntry("guild.db"); using var w = new StreamWriter(e.Open()); w.Write(new string('x', 500)); }
        Assert.Throws<InvalidDataException>(() => BackupService.StageRestore(zip, _dir));
        Assert.False(Directory.Exists(Path.Combine(_dir, BackupService.PendingDir)));
        var empty = Path.Combine(_dir, "empty.zip"); using (ZipFile.Open(empty, ZipArchiveMode.Create)) { }
        Assert.Throws<InvalidDataException>(() => BackupService.StageRestore(empty, _dir));
    }

    [Fact]
    public void Xlsx_is_a_valid_package_and_text_never_becomes_a_formula()
    {
        var path = Path.Combine(_dir, "x.xlsx");
        XlsxWriter.Write(path, [new XlsxSheet("Members: all/1", ["Account", "Units"], [["=cmd|' /C calc'!A0", 5L], ["Bob & <Co> \u0001", 2.5], ["", null]])]);
        using var zip = ZipFile.OpenRead(path);
        foreach (var e in zip.Entries.Where(e => e.Name.EndsWith(".xml") || e.Name.EndsWith(".rels")))
        { using var s = e.Open(); System.Xml.Linq.XDocument.Load(s); }              // every part is well-formed XML
        var sheet = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()).ReadToEnd();
        Assert.False(sheet.Contains("<f>"), "formula element"); Assert.Contains("t=\"inlineStr\"", sheet); Assert.Contains("&amp;", sheet); Assert.False(sheet.Contains((char)1), "control char");
        Assert.Contains("name=\"Members all1\"", new StreamReader(zip.GetEntry("xl/workbook.xml")!.Open()).ReadToEnd());   // illegal sheet-name characters removed
    }
}
