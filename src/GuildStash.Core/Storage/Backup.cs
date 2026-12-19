using System.IO.Compression;

namespace GuildStash.Core.Storage;

/// <summary>
/// One-file backup (zip: guild.db + settings.json) and restore. A restore is staged and applied at the next start, before the
/// database is opened, so the live file is never replaced under a running program; the replaced database is kept as .bak.
/// </summary>
public static class BackupService
{
    public const string DbName = "guild.db", SettingsName = "settings.json", PendingDir = "restore-pending";
    private static readonly byte[] SqliteMagic = "SQLite format 3\0"u8.ToArray();

    public static void Create(GuildDb db, string dir, string zipPath)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "gsb_" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            db.BackupTo(tmp);
            if (File.Exists(zipPath)) File.Delete(zipPath);
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            zip.CreateEntryFromFile(tmp, DbName, CompressionLevel.Optimal);
            var settings = Path.Combine(dir, SettingsName);
            if (File.Exists(settings)) zip.CreateEntryFromFile(settings, SettingsName, CompressionLevel.Optimal);
        }
        finally { try { File.Delete(tmp); } catch { /* temp file, best effort */ } }
    }

    /// <summary>Validates the zip (must hold a real SQLite database) and stages it. Throws <see cref="InvalidDataException"/> otherwise.</summary>
    public static void StageRestore(string zipPath, string dir)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var dbEntry = zip.GetEntry(DbName) ?? throw new InvalidDataException("The archive does not contain " + DbName);
        if (dbEntry.Length < 100 || dbEntry.Length > 4L * 1024 * 1024 * 1024) throw new InvalidDataException("Unexpected database size");
        var pending = Path.Combine(dir, PendingDir);
        if (Directory.Exists(pending)) Directory.Delete(pending, true);
        Directory.CreateDirectory(pending);
        dbEntry.ExtractToFile(Path.Combine(pending, DbName), true);
        var head = new byte[SqliteMagic.Length];
        using (var f = File.OpenRead(Path.Combine(pending, DbName))) f.ReadExactly(head);
        if (!head.SequenceEqual(SqliteMagic)) { Directory.Delete(pending, true); throw new InvalidDataException("The archive does not contain a valid database"); }
        if (zip.GetEntry(SettingsName) is { } se) se.ExtractToFile(Path.Combine(pending, SettingsName), true);
    }

    /// <summary>Call before opening the database. Returns true when a staged restore was applied.</summary>
    public static bool ApplyPendingRestore(string dir)
    {
        var pending = Path.Combine(dir, PendingDir); var newDb = Path.Combine(pending, DbName);
        if (!File.Exists(newDb)) return false;
        var live = Path.Combine(dir, DbName);
        // the previous instance may still be shutting down (restart right after staging): wait for it to release the file
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(live)) File.Move(live, live + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true);
                break;
            }
            catch (IOException) when (attempt < 40) { Thread.Sleep(250); }
        }
        foreach (var ext in new[] { "-wal", "-shm" }) if (File.Exists(live + ext)) File.Delete(live + ext);
        File.Move(newDb, live);
        var ns = Path.Combine(pending, SettingsName);
        if (File.Exists(ns)) RestoreSettings(ns, dir);
        Directory.Delete(pending, true);
        return true;
    }

    /// <summary>
    /// A backup is untrusted input (it may come from someone else): take the harmless preferences from it, but keep this machine's
    /// own update source, watched folder and trusted folders - otherwise a crafted settings.json could redirect the updater or
    /// switch on silent imports.
    /// </summary>
    private static void RestoreSettings(string stagedFile, string dir)
    {
        GuildSettings restored;
        try { restored = System.Text.Json.JsonSerializer.Deserialize<GuildSettings>(File.ReadAllText(stagedFile)) ?? new(); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException) { return; }       // unreadable settings: keep the current ones
        var current = GuildSettings.Load(dir);
        restored.UpdateRepo = current.UpdateRepo; restored.CheckUpdates = current.CheckUpdates; restored.LastUpdateCheck = current.LastUpdateCheck;
        restored.WatchFolder = current.WatchFolder; restored.WatchEnabled = current.WatchEnabled; restored.TrustedFolders = current.TrustedFolders;
        restored.Save(dir);
    }
}
