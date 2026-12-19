using GuildStash.Core.Import;
using Microsoft.Data.Sqlite;

namespace GuildStash.Core.Storage;

public sealed record Review(string OpKey, bool Reviewed, string Note);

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
    }

    private void Exec(string sql) { using var cmd = _c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    /// <summary>
    /// Overlap-safe insert: for each fingerprint the DB ends up with max(existing, inCurrentFile) rows, so re-importing
    /// an overlapping export adds nothing, while genuinely repeated identical operations inside one file are all kept.
    /// </summary>
    public ImportResult Import(string file, IReadOnlyList<GuildOp> ops, int skipped, IReadOnlyList<string> warnings)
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
        using var ins = _c.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT OR IGNORE INTO ops(key,fp,guild,league,ticks,exact,account,stash,item,qty,qty_approx,action,x,y,source,sid) VALUES($key,$fp,$g,$l,$t,$e,$a,$s,$i,$q,$qa,$ac,$x,$y,$src,$sid)";
        foreach (var p in new[] { "$key", "$fp", "$g", "$l", "$t", "$e", "$a", "$s", "$i", "$q", "$qa", "$ac", "$x", "$y", "$src", "$sid" }) ins.Parameters.Add(new SqliteParameter(p, null));
        foreach (var grp in ops.GroupBy(o => o.Fingerprint))
        {
            var have = existing.GetValueOrDefault(grp.Key);
            int n = 0;
            foreach (var o in grp)
            {
                if (n++ < have || (grp.Key.StartsWith("id:") && n > 1)) continue;   // id-keyed rows are unique by definition
                o.Key = $"{o.Fingerprint}#{n}";
                Set(ins, "$key", o.Key); Set(ins, "$fp", o.Fingerprint); Set(ins, "$g", o.GuildId); Set(ins, "$l", o.League);
                Set(ins, "$t", o.TimeUtc?.Ticks); Set(ins, "$e", o.HasExactTime ? 1 : 0); Set(ins, "$a", o.Account); Set(ins, "$s", o.Stash);
                Set(ins, "$i", o.Item); Set(ins, "$q", o.Quantity); Set(ins, "$qa", o.QuantityApprox ? 1 : 0); Set(ins, "$ac", (int)o.Action);
                Set(ins, "$x", o.X); Set(ins, "$y", o.Y); Set(ins, "$src", o.SourceFile); Set(ins, "$sid", o.SourceId);
                inserted += ins.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return new ImportResult(file, ops.Count + skipped, inserted, ops.Count - inserted, skipped, warnings);
    }

    private static void Set(SqliteCommand c, string name, object? v) => c.Parameters[name].Value = v ?? DBNull.Value;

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
        var res = db.Import(name, ops, skipped, warnings);
        db.RecordImport(name, hash, opt.GuildId, res.RowsRead, res.RowsInserted);
        return res;
    }
}
