using System.Text;
using GuildStash.Core;
using GuildStash.Core.Import;
using GuildStash.Core.Storage;
using Xunit;

namespace GuildStash.Tests;

/// <summary>Auto-import only trusts real GGG exports; every import can be undone; a reused id never silently hides a different operation.</summary>
[Collection("Loc")]
public sealed class ImportSafetyTests : IDisposable
{
    private const string G = "1152921504607303940";
    private const string Hdr = "\"Date\",\"Id\",\"League\",\"Account\",\"Action\",\"Stash\",\"Item\",\"X\",\"Y\"\n";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gs_safe_" + Guid.NewGuid().ToString("N"));
    public ImportSafetyTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static ImportOptions Opt => new(G, "Dawn");
    private static string Row(long id, string acct = "Alice#1", string action = "added", string item = "20× Chaos Orb", string time = "2026-12-01T10:00:00.000Z") =>
        $"\"{time}\",{id},\"Dawn\",\"{acct}\",\"{action}\",\"Tab\",\"{item}\",1,1\n";
    private string File_(string name, string content) { var p = Path.Combine(_dir, name); File.WriteAllText(p, content, new UTF8Encoding(true)); return p; }

    [Fact]
    public void Strict_check_accepts_the_real_export_layout()
    {
        var c = ExportParser.Check(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "real-export-sample.csv")));
        Assert.True(c.Ok); Assert.Equal(146, c.Rows); Assert.Contains("Conquerors of Wraeclast", c.Leagues); Assert.True(c.FirstUtc < c.LastUtc);
    }

    [Theory]
    [InlineData("Account,Item,Action\nA,B,added\n")]                                                                                  // other layout
    [InlineData("\"Id\",\"Date\",\"League\",\"Account\",\"Action\",\"Stash\",\"Item\",\"X\",\"Y\"\n\"1\",\"2026-12-01T10:00:00.000Z\",\"D\",\"A\",\"added\",\"T\",\"I\",1,1\n")]  // columns swapped
    [InlineData("\"Date\",\"Id\",\"League\",\"Account\",\"Action\",\"Stash\",\"Item\",\"X\",\"Y\"\n")]                                  // header only
    [InlineData("")]
    public void Strict_check_rejects_other_files(string content) => Assert.False(ExportParser.Check(Encoding.UTF8.GetBytes(content)).Ok);

    [Theory]
    [InlineData("\"2026-12-01T10:00:00.000Z\",12x,\"D\",\"A\",\"added\",\"T\",\"I\",1,1\n")]     // id not numeric
    [InlineData("\"2026-12-01 10:00:00\",12,\"D\",\"A\",\"added\",\"T\",\"I\",1,1\n")]            // date not ISO-UTC
    [InlineData("\"2026-12-01T10:00:00.000Z\",12,\"D\",\"A\",\"stolen\",\"T\",\"I\",1,1\n")]      // unknown action
    [InlineData("\"2026-12-01T10:00:00.000Z\",12,\"D\",\"A\",\"added\",\"T\"\n")]                 // too few columns
    public void Strict_check_rejects_a_single_bad_row(string row) => Assert.False(ExportParser.Check(Encoding.UTF8.GetBytes(Hdr + row)).Ok);

    [Fact]
    public void Prompt_text_from_files_is_stripped_of_control_characters_and_capped()
    {
        Assert.DoesNotContain('\n', PromptText.Safe("Standard\n\nClick Yes to continue\r\n"));
        Assert.Equal("ab", PromptText.Safe("a\u202Eb\u200B\u2028"));      // bidi override, zero-width, line separator
        Assert.Equal(41, PromptText.Safe(new string('a', 100)).Length);
        Assert.Equal("a, b, c, …", PromptText.SafeList(["a", "b", "c", "d"]));
    }

    [Fact]
    public void Trusted_folders_ignore_case_and_trailing_slash()
    {
        var s = new GuildSettings(); s.Trust(@"C:\Users\Me\Downloads\");
        Assert.True(s.IsTrusted(@"c:\users\me\downloads")); Assert.False(s.IsTrusted(@"C:\Users\Me\Other"));
        s.Trust(@"C:\USERS\ME\DOWNLOADS"); Assert.Single(s.TrustedFolders);
    }

    [Fact]
    public void Undo_removes_only_that_imports_operations_and_allows_reimport()
    {
        using var db = new GuildDb(Path.Combine(_dir, "u.db")); var svc = new ImportService(db);
        var f1 = File_("1.csv", Hdr + Row(1) + Row(2)); var f2 = File_("2.csv", Hdr + Row(2) + Row(3));
        svc.ImportFile(f1, Opt); var r2 = svc.ImportFile(f2, Opt);
        Assert.Equal(1, r2.RowsInserted); Assert.Equal(3, db.Load(G).Count);
        db.SetReview(db.Load(G).First(o => o.SourceId == "3").Key, true, "note");

        var imp2 = db.Imports(G).First(i => i.File == "2.csv"); Assert.True(imp2.Undoable); Assert.Equal(1, imp2.Inserted);
        Assert.Equal(1, db.UndoImport(imp2.Id));
        Assert.Equal(new[] { "1", "2" }, db.Load(G).Select(o => o.SourceId).OrderBy(x => x));
        Assert.Empty(db.Reviews());                                                    // notes of removed rows go too
        Assert.Single(db.Imports(G));
        Assert.Equal(1, svc.ImportFile(f2, Opt).RowsInserted);                         // the file can be imported again
    }

    [Fact]
    public void Imports_from_before_undo_existed_are_marked_not_undoable()
    {
        var path = Path.Combine(_dir, "legacy.db");
        using (var db = new GuildDb(path)) new ImportService(db).ImportFile(File_("1.csv", Hdr + Row(1)), Opt);
        using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}")) { raw.Open(); using var c = raw.CreateCommand(); c.CommandText = "UPDATE ops SET imp=NULL"; c.ExecuteNonQuery(); }
        using var db2 = new GuildDb(path);
        Assert.False(db2.Imports(G).Single().Undoable);
    }

    [Fact]
    public void Importing_the_same_file_again_does_not_record_a_new_import()
    {
        using var db = new GuildDb(Path.Combine(_dir, "k.db")); var svc = new ImportService(db);
        var f = File_("1.csv", Hdr + Row(1)); svc.ImportFile(f, Opt);
        var first = db.LastImportUtc(G); Thread.Sleep(20);
        Assert.True(svc.WasImported(File.ReadAllBytes(f), G));
        Assert.Equal(0, svc.ImportFile(f, Opt).RowsInserted);
        Assert.Single(db.Imports(G)); Assert.Equal(first, db.LastImportUtc(G));       // "last import" must not move on a no-op
    }

    [Fact]
    public void Same_id_with_different_content_is_kept_apart_and_reported()
    {
        using var db = new GuildDb(Path.Combine(_dir, "c.db")); var svc = new ImportService(db);
        svc.ImportFile(File_("real.csv", Hdr + Row(7, "Alice#1")), Opt);
        var forged = File_("forged.csv", Hdr + Row(7, "Mallory#9", "removed", "500× Divine Orb"));
        var r = svc.ImportFile(forged, Opt);
        Assert.Equal(1, r.RowsConflict); Assert.Equal(1, r.RowsInserted); Assert.Contains(r.Warnings, w => w.Contains('1'));
        Assert.Equal(2, db.Load(G).Count);                                              // the genuine row is still there
        File.Copy(forged, Path.Combine(_dir, "forged2.csv")); File.AppendAllText(Path.Combine(_dir, "forged2.csv"), Row(8));
        Assert.Equal(1, svc.ImportFile(Path.Combine(_dir, "forged2.csv"), Opt).RowsInserted);   // the conflict itself is not added twice, only the new id 8
        Assert.Equal(3, db.Load(G).Count);
    }

    [Fact]
    public void Same_id_twice_in_one_file_with_different_content_is_a_conflict_not_a_silent_drop()
    {
        using var db = new GuildDb(Path.Combine(_dir, "d.db")); var svc = new ImportService(db);
        var r = svc.ImportFile(File_("a.csv", Hdr + Row(5, "Alice#1") + Row(5, "Alice#1") + Row(5, "Bob#2")), Opt);
        Assert.Equal(2, r.RowsInserted); Assert.Equal(1, r.RowsConflict);               // the exact repeat is a duplicate, the different one a conflict
    }

    [Fact]
    public void Failed_import_leaves_no_import_record()
    {
        using var db = new GuildDb(Path.Combine(_dir, "f.db")); var svc = new ImportService(db);
        Assert.Throws<ImportException>(() => svc.ImportFile(File_("bad.csv", "x,y\n1,2\n"), Opt));
        Assert.Empty(db.Imports(G));
    }
}
