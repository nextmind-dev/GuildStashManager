using System.Security.Cryptography;
using System.Text;
using GuildStash.Core.Import;
using Microsoft.Data.Sqlite;

namespace GuildStash.Core.Storage;

public sealed record Review(string OpKey, bool Reviewed, string Note);

/// <summary>One imported file. <see cref="Undoable"/> is false for imports made before undo existed (their rows carry no import id).</summary>
public sealed record ImportRecord(long Id, string File, DateTime AtUtc, int Rows, int Inserted, bool Undoable);

/// <summary>Local SQLite history. Per-guild/league separation is by columns; the same file survives restarts.</summary>
public sealed class GuildDb : IDisposable
{
    private readonly SqliteConnection _c;

    public GuildDb(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _c = new SqliteConnection($"Data Source={path}");
        _c.Open();
        Exec("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS ops(
              key TEXT PRIMARY KEY, fp TEXT NOT NULL, guild TEXT NOT NULL, league TEXT NOT NULL, ticks INTEGER NULL, exact INTEGER NOT NULL,
              account TEXT NOT NULL, stash TEXT NOT NULL, item TEXT NOT NULL, qty INTEGER NULL, qty_approx INTEGER NOT NULL,
              action INTEGER NOT NULL, x INTEGER NULL, y INTEGER NULL, source TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_ops_fp ON ops(guild, fp);
            CREATE INDEX IF NOT EXISTS ix_ops_gl ON ops(guild, league);
            CREATE TABLE IF NOT EXISTS reviews(op_key TEXT PRIMARY KEY, reviewed INTEGER NOT NULL, note TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS imports(id INTEGER PRIMARY KEY AUTOINCREMENT, file TEXT, hash TEXT, guild TEXT, at TEXT, rows INTEGER, inserted INTEGER);
            """);
        try { Exec("ALTER TABLE ops ADD COLUMN sid TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { /* column already exists */ }
        try { Exec("ALTER TABLE ops ADD COLUMN imp INTEGER NULL"); } catch (SqliteException) { /* column already exists */ }
    }

    private void Exec(string sql) { using var cmd = _c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    /// <summary>
    /// Overlap-safe insert: for each fingerprint the DB ends up with max(existing, inCurrentFile) rows, so re-importing
    /// an overlapping export adds nothing, while genuinely repeated identical operations inside one file are all kept.
    /// </summary>
    public ImportResult Import(string file, IReadOnlyList<GuildOp> ops, int skipped, IReadOnlyList<string> warnings, long importId = 0)
    {
        using var tx = _c.BeginTransaction();
        int inserted = 0;
        var guild = ops.Count > 0 ? ops[0].GuildId : "";
        var existing = new Dictionary<string, int>();
        using (var q = _c.CreateCommand())
        {
            q.Transaction = tx; q.CommandText = "SELECT fp, COUNT(*) FROM ops WHERE guild=$g GROUP BY fp"; q.Parameters.AddWithValue("$g", guild);
            using var rd = q.ExecuteReader();
            while (rd.Read()) existing[rd.GetString(0)] = rd.GetInt32(1);
        }
        // content of already stored id-keyed rows: an id seen again must describe the same operation, otherwise it is a conflict
        var storedContent = new Dictionary<string, string>();
        using (var q = _c.CreateCommand())
        {
            q.Transaction = tx; q.CommandText = "SELECT fp, ticks, account, action, item FROM ops WHERE guild=$g AND sid<>''"; q.Parameters.AddWithValue("$g", guild);
            using var rd = q.ExecuteReader();
            while (rd.Read()) storedContent[rd.GetString(0)] = $"{(rd.IsDBNull(1) ? null : rd.GetInt64(1))}|{rd.GetString(2).ToLowerInvariant()}|{rd.GetInt32(3)}|{rd.GetString(4).ToLowerInvariant()}";
        }
        using var ins = _c.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT OR IGNORE INTO ops(key,fp,guild,league,ticks,exact,account,stash,item,qty,qty_approx,action,x,y,source,sid,imp) VALUES($key,$fp,$g,$l,$t,$e,$a,$s,$i,$q,$qa,$ac,$x,$y,$src,$sid,$imp)";
        foreach (var p in new[] { "$key", "$fp", "$g", "$l", "$t", "$e", "$a", "$s", "$i", "$q", "$qa", "$ac", "$x", "$y", "$src", "$sid", "$imp" }) ins.Parameters.Add(new SqliteParameter(p, null));
        void Insert(GuildOp o)
        {
            Set(ins, "$key", o.Key); Set(ins, "$fp", o.Fingerprint); Set(ins, "$g", o.GuildId); Set(ins, "$l", o.League);
            Set(ins, "$t", o.TimeUtc?.Ticks); Set(ins, "$e", o.HasExactTime ? 1 : 0); Set(ins, "$a", o.Account); Set(ins, "$s", o.Stash);
            Set(ins, "$i", o.Item); Set(ins, "$q", o.Quantity); Set(ins, "$qa", o.QuantityApprox ? 1 : 0); Set(ins, "$ac", (int)o.Action);
            Set(ins, "$x", o.X); Set(ins, "$y", o.Y); Set(ins, "$src", o.SourceFile); Set(ins, "$sid", o.SourceId); Set(ins, "$imp", importId == 0 ? null : importId);
            inserted += ins.ExecuteNonQuery();
        }
        int conflicts = 0; var seenConflict = new HashSet<string>();
        foreach (var grp in ops.GroupBy(o => o.Fingerprint))
        {
            if (grp.Key.StartsWith("id:"))
            {
                // id-keyed rows are unique by definition; the same id with other content is kept apart and reported, never silently merged
                var primary = storedContent.GetValueOrDefault(grp.Key);
                foreach (var o in grp)
                {
                    var c = Content(o);
                    if (primary == null) { primary = c; o.Key = o.Fingerprint + "#1"; Insert(o); continue; }
                    if (c == primary) continue;
                    var cfp = grp.Key + "~x" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(c)))[..8];
                    if (existing.ContainsKey(cfp) || !seenConflict.Add(cfp)) continue;
                    o.Fingerprint = cfp; o.Key = cfp + "#1"; conflicts++; Insert(o);
                }
                continue;
            }
            var have = existing.GetValueOrDefault(grp.Key);
            int n = 0;
            foreach (var o in grp)
            {
                if (n++ < have) continue;
                o.Key = $"{o.Fingerprint}#{n}"; Insert(o);
            }
        }
        tx.Commit();
        var warn = conflicts == 0 ? warnings : [.. warnings, Loc.F("{0} wpisów ma to samo ID co istniejące, ale inną treść – zachowano oba (sprawdź je ręcznie).", conflicts)];
        return new ImportResult(file, ops.Count + skipped, inserted, ops.Count - inserted, skipped, warn, conflicts);
    }

    private static string Content(GuildOp o) => $"{o.TimeUtc?.Ticks}|{o.Account.ToLowerInvariant()}|{(int)o.Action}|{o.Item.ToLowerInvariant()}";

    private static void Set(SqliteCommand c, string name, object? v) => c.Parameters[name].Value = v ?? DBNull.Value;

    /// <summary>Registers an import before its rows are inserted, so every row can carry the id needed to undo it later.</summary>
    public long BeginImport(string file, string hash, string guild)
    {
        RecordImport(file, hash, guild, 0, 0);
        using var c = _c.CreateCommand(); c.CommandText = "SELECT last_insert_rowid()";
        return (long)c.ExecuteScalar()!;
    }

    public void FinishImport(long id, int rows, int inserted)
    {
        using var c = _c.CreateCommand(); c.CommandText = "UPDATE imports SET rows=$r, inserted=$i WHERE id=$id";
        c.Parameters.AddWithValue("$r", rows); c.Parameters.AddWithValue("$i", inserted); c.Parameters.AddWithValue("$id", id); c.ExecuteNonQuery();
    }

    public List<ImportRecord> Imports(string guild, int take = 30)
    {
        using var c = _c.CreateCommand();
        c.CommandText = "SELECT i.id, i.file, i.at, i.rows, i.inserted, (SELECT COUNT(*) FROM ops o WHERE o.imp = i.id) FROM imports i WHERE i.guild=$g ORDER BY i.id DESC LIMIT $n";
        c.Parameters.AddWithValue("$g", guild); c.Parameters.AddWithValue("$n", take);
        using var r = c.ExecuteReader(); var list = new List<ImportRecord>();
        while (r.Read())
            list.Add(new ImportRecord(r.GetInt64(0), r.GetString(1), DateTime.Parse(r.GetString(2), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime(),
                r.GetInt32(3), r.GetInt32(4), r.GetInt32(4) == 0 || r.GetInt32(5) > 0));
        return list;
    }

    /// <summary>Removes the operations added by one import (and their review notes) and forgets the file, so it can be imported again.</summary>
    public int UndoImport(long importId)
    {
        using var tx = _c.BeginTransaction();
        int Run(string sql) { using var c = _c.CreateCommand(); c.Transaction = tx; c.CommandText = sql; c.Parameters.AddWithValue("$id", importId); return c.ExecuteNonQuery(); }
        Run("DELETE FROM reviews WHERE op_key IN (SELECT key FROM ops WHERE imp=$id)");
        var removed = Run("DELETE FROM ops WHERE imp=$id");
        Run("DELETE FROM imports WHERE id=$id");
        tx.Commit();
        return removed;
    }

    public void RecordImport(string file, string hash, string guild, int rows, int inserted)
    {
        using var c = _c.CreateCommand();
        c.CommandText = "INSERT INTO imports(file,hash,guild,at,rows,inserted) VALUES($f,$h,$g,$at,$r,$i)";
        c.Parameters.AddWithValue("$f", file); c.Parameters.AddWithValue("$h", hash); c.Parameters.AddWithValue("$g", guild);
        c.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("o")); c.Parameters.AddWithValue("$r", rows); c.Parameters.AddWithValue("$i", inserted);
        c.ExecuteNonQuery();
    }

    public bool WasImported(string hash, string guild)
    {
        using var c = _c.CreateCommand();
        c.CommandText = "SELECT 1 FROM imports WHERE hash=$h AND guild=$g LIMIT 1"; c.Parameters.AddWithValue("$h", hash); c.Parameters.AddWithValue("$g", guild);
        return c.ExecuteScalar() != null;
    }

    public DateTime? LastImportUtc(string guild)
    {
        using var c = _c.CreateCommand();
        c.CommandText = "SELECT MAX(at) FROM imports WHERE guild=$g"; c.Parameters.AddWithValue("$g", guild);
        return c.ExecuteScalar() is string s && DateTime.TryParse(s, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : null;
    }

    public List<string> Leagues(string guild)
    {
        using var c = _c.CreateCommand();
        c.CommandText = "SELECT league FROM ops WHERE guild=$g GROUP BY league ORDER BY MAX(ticks) DESC, league"; c.Parameters.AddWithValue("$g", guild);
        using var r = c.ExecuteReader(); var l = new List<string>();
        while (r.Read()) l.Add(r.GetString(0));
        return l;
    }

    public List<GuildOp> Load(string guild, string? league = null)
    {
        using var c = _c.CreateCommand();
        c.CommandText = "SELECT key,fp,guild,league,ticks,exact,account,stash,item,qty,qty_approx,action,x,y,source,sid FROM ops WHERE guild=$g" + (league != null ? " AND league=$l" : "");
        c.Parameters.AddWithValue("$g", guild); if (league != null) c.Parameters.AddWithValue("$l", league);
        using var r = c.ExecuteReader(); var list = new List<GuildOp>();
        while (r.Read())
            list.Add(new GuildOp
            {
                Key = r.GetString(0), Fingerprint = r.GetString(1), GuildId = r.GetString(2), League = r.GetString(3),
                TimeUtc = r.IsDBNull(4) ? null : new DateTime(r.GetInt64(4), DateTimeKind.Utc), HasExactTime = r.GetInt32(5) == 1,
                Account = r.GetString(6), Stash = r.GetString(7), Item = r.GetString(8), Quantity = r.IsDBNull(9) ? null : r.GetInt64(9),
                QuantityApprox = r.GetInt32(10) == 1, Action = (OpAction)r.GetInt32(11), X = r.IsDBNull(12) ? null : r.GetInt32(12),
                Y = r.IsDBNull(13) ? null : r.GetInt32(13), SourceFile = r.GetString(14), SourceId = r.GetString(15),
            });
        return list;
    }

    public Dictionary<string, Review> Reviews()
    {
        using var c = _c.CreateCommand(); c.CommandText = "SELECT op_key,reviewed,note FROM reviews";
        using var r = c.ExecuteReader(); var d = new Dictionary<string, Review>();
        while (r.Read()) d[r.GetString(0)] = new Review(r.GetString(0), r.GetInt32(1) == 1, r.GetString(2));
        return d;
    }

    public void SetReview(string opKey, bool reviewed, string note)
    {
        using var c = _c.CreateCommand();
        c.CommandText = "INSERT INTO reviews VALUES($k,$r,$n) ON CONFLICT(op_key) DO UPDATE SET reviewed=$r, note=$n";
        c.Parameters.AddWithValue("$k", opKey); c.Parameters.AddWithValue("$r", reviewed ? 1 : 0); c.Parameters.AddWithValue("$n", note);
        c.ExecuteNonQuery();
    }

    /// <summary>Consistent copy of the live database (safe while the app is using it).</summary>
    public void BackupTo(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        using var c = _c.CreateCommand(); c.CommandText = "VACUUM INTO $p"; c.Parameters.AddWithValue("$p", path); c.ExecuteNonQuery();
    }

    public void Dispose() { SqliteConnection.ClearPool(_c); _c.Dispose(); }
}

/// <summary>Import orchestration: parse -> dedupe-insert, skipping byte-identical files already imported.</summary>
public sealed class ImportService(GuildDb db)
{
    public ImportResult ImportFile(string path, ImportOptions opt)
    {
        var bytes = File.ReadAllBytes(path);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes));
        var name = Path.GetFileName(path);
        var (ops, skipped, warnings) = ExportParser.Parse(bytes, name, opt);
        if (db.WasImported(hash, opt.GuildId)) return db.Import(name, ops, skipped, warnings);     // byte-identical file seen before: a no-op, and not recorded again
        var id = db.BeginImport(name, hash, opt.GuildId);
        try
        {
            var res = db.Import(name, ops, skipped, warnings, id);
            db.FinishImport(id, res.RowsRead, res.RowsInserted);
            return res;
        }
        catch { db.UndoImport(id); throw; }
    }

    /// <summary>True when this exact file was imported before (and not undone).</summary>
    public bool WasImported(byte[] bytes, string guild) => db.WasImported(Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes)), guild);
}
