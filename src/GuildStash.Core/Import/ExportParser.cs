using System.Security.Cryptography;
using System.Text;

namespace GuildStash.Core.Import;

public sealed record ImportOptions(string GuildId, string? FallbackLeague = null, TimeSpan? AssumedOffset = null);

/// <summary>
/// Header-driven parser for the guild stash-history CSV. The real export layout is not documented by GGG, so columns are
/// matched by (English/Polish) header aliases rather than position; unknown layouts fail loudly instead of guessing.
/// </summary>
public static class ExportParser
{
    private static readonly Dictionary<string, string[]> Aliases = new()
    {
        ["id"] = ["id", "entryid", "logid"],
        ["time"] = ["date", "time", "datetime", "timestamp", "data", "czas", "dataigodzina", "when"],
        ["account"] = ["account", "accountname", "player", "user", "member", "konto", "gracz", "who"],
        ["league"] = ["league", "liga"],
        ["stash"] = ["stash", "stashtab", "tab", "tabname", "zakladka", "stashname"],
        ["item"] = ["item", "itemname", "name", "przedmiot", "nazwa"],
        ["qty"] = ["quantity", "qty", "count", "amount", "stack", "stacksize", "ilosc", "number"],
        ["action"] = ["action", "type", "operation", "akcja", "operacja"],
        ["x"] = ["x", "posx", "xpos", "positionx"],
        ["y"] = ["y", "posy", "ypos", "positiony"],
    };

    private static readonly string[] GggHeader = ["date", "id", "league", "account", "action", "stash", "item", "x", "y"];

    /// <summary>
    /// Strict signature of the official guild stash-history export (exact header, numeric entry ids, ISO-UTC dates, known
    /// actions). Anything that automatically picks up files (watched folder, start-up scan) must pass this; a manual
    /// import of a file the admin chose is allowed to be more lenient.
    /// </summary>
    public static ExportCheck Check(byte[] bytes)
    {
        static ExportCheck Fail(string why) => new(false, why, 0, null, null, []);
        if (bytes.Length == 0 || bytes.Length > 64 * 1024 * 1024) return Fail("size");
        List<string[]> rows;
        try { rows = CsvText.Parse(CsvText.Decode(bytes), ','); } catch (Exception) { return Fail("unreadable"); }
        if (rows.Count < 2) return Fail("no data rows");
        if (!rows[0].Select(h => h.Trim().ToLowerInvariant()).SequenceEqual(GggHeader)) return Fail("header");
        DateTime? first = null, last = null; var leagues = new SortedSet<string>(StringComparer.OrdinalIgnoreCase); int n = 0;
        foreach (var r in rows.Skip(1))
        {
            if (r.All(string.IsNullOrWhiteSpace)) continue;
            if (r.Length != GggHeader.Length) return Fail("columns");
            if (r[1].Length == 0 || !r[1].All(char.IsAsciiDigit)) return Fail("id");
            if (!System.Text.RegularExpressions.Regex.IsMatch(r[0], @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z$") ||
                !DateTime.TryParse(r[0], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)) return Fail("date");
            if (!r[4].Trim().ToLowerInvariant().Equals("added") && !r[4].Trim().ToLowerInvariant().Equals("removed") && !r[4].Trim().ToLowerInvariant().Equals("modified")) return Fail("action");
            if (r[3].Trim().Length == 0 || r[6].Trim().Length == 0) return Fail("empty");
            first = first == null || t < first ? t : first; last = last == null || t > last ? t : last; leagues.Add(r[2].Trim()); n++;
        }
        return n == 0 ? Fail("no data rows") : new ExportCheck(true, "", n, first, last, leagues.ToList());
    }

    public static (List<GuildOp> Ops, int Skipped, List<string> Warnings) Parse(byte[] bytes, string fileName, ImportOptions opt)
    {
        var text = CsvText.Decode(bytes);
        var rows = CsvText.Parse(text, CsvText.DetectSeparator(text));
        rows.RemoveAll(r => r.Length > 0 && r[0].StartsWith("sep=", StringComparison.OrdinalIgnoreCase) && r.Length == 1);
        if (rows.Count == 0) throw new ImportException("Plik jest pusty.");

        var header = rows[0].Select(Norm).ToArray();
        var col = new Dictionary<string, int>();
        foreach (var (field, names) in Aliases)
        {
            var i = Array.FindIndex(header, h => names.Contains(h));
            if (i >= 0) col[field] = i;
        }
        var missing = new[] { "account", "item", "action" }.Where(f => !col.ContainsKey(f)).ToList();
        if (missing.Count > 0)
            throw new ImportException(Loc.F("Nieznany format CSV: brak kolumn [{0}]. Nagłówek: {1}", string.Join(", ", missing), string.Join(" | ", rows[0])));

        string Cell(string[] r, string f) => col.TryGetValue(f, out var i) && i < r.Length ? r[i].Trim() : "";

        var warnings = new List<string>();
        var dp = new DateParser(rows.Skip(1).Select(r => Cell(r, "time")), opt.AssumedOffset ?? TimeSpan.Zero);
        if (!col.ContainsKey("time")) warnings.Add(Loc.T("CSV nie zawiera daty - wpisy bez czasu."));
        else if (dp.Ambiguous) warnings.Add(Loc.T("Format daty niejednoznaczny (dzień/miesiąc) - przyjęto DD/MM."));
        if (!col.ContainsKey("qty")) warnings.Add(Loc.T("CSV nie zawiera ilości - ilości nieznane."));
        if (!col.ContainsKey("league") && string.IsNullOrWhiteSpace(opt.FallbackLeague)) warnings.Add(Loc.T("Brak ligi w pliku - przypisano 'Unknown'."));

        var ops = new List<GuildOp>(); int skipped = 0;
        foreach (var r in rows.Skip(1))
        {
            if (r.All(string.IsNullOrWhiteSpace)) continue;
            var account = Cell(r, "account"); var rawItem = Cell(r, "item");
            if (account.Length == 0 || rawItem.Length == 0) { skipped++; continue; }

            var (qty, approx) = ValueParsers.ParseQuantity(Cell(r, "qty"));
            var (name, prefixQty) = ValueParsers.SplitLeadingQuantity(rawItem);
            if (qty == null && prefixQty != null) qty = prefixQty;
            var (time, exact) = dp.Parse(Cell(r, "time"));
            var league = Cell(r, "league");
            if (league.Length == 0) league = opt.FallbackLeague ?? "Unknown";

            ops.Add(new GuildOp
            {
                GuildId = opt.GuildId, League = league, TimeUtc = time, HasExactTime = exact, Account = account,
                Stash = Cell(r, "stash"), Item = name, Quantity = qty, QuantityApprox = approx,
                Action = ValueParsers.ParseAction(Cell(r, "action")), X = ValueParsers.ParseInt(Cell(r, "x")),
                Y = ValueParsers.ParseInt(Cell(r, "y")), SourceFile = fileName, SourceId = Cell(r, "id"),
            });
        }
        foreach (var o in ops) o.Fingerprint = Fingerprint(o);
        if (ops.Any(o => o.Action == OpAction.Unknown)) warnings.Add(Loc.F("{0} wpisów z nierozpoznanym rodzajem operacji.", ops.Count(o => o.Action == OpAction.Unknown)));
        return (ops, skipped, warnings);
    }

    public static string Fingerprint(GuildOp o)
    {
        // GGG exports carry a unique entry Id: it is the authoritative dedup key when present.
        if (o.SourceId.Length > 0) return $"id:{o.GuildId}:{o.SourceId}";
        var s = string.Join("\u001F", o.GuildId, o.League.ToLowerInvariant(), o.TimeUtc?.Ticks.ToString() ?? "", o.HasExactTime ? "1" : "0",
            o.Account.ToLowerInvariant(), o.Stash.ToLowerInvariant(), o.Item.ToLowerInvariant(), o.Quantity?.ToString() ?? "",
            o.Action, o.X?.ToString() ?? "", o.Y?.ToString() ?? "");
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)));
    }

    private static string Norm(string h)
    {
        var d = h.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in d) if (char.IsLetterOrDigit(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString().Replace("ł", "l");
    }
}

public static class PromptText
{
    /// <summary>Text taken from a file (league names, file names) is shown in a confirmation prompt: strip control characters/newlines and cap the length so it cannot fake extra prompt wording.</summary>
    public static string Safe(string? s, int max = 40)
    {
        // drop control, format (bidi overrides, zero-width), line/paragraph separators, private-use and lone surrogates
        static bool Bad(char c) => char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator
            or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned || char.IsSurrogate(c);
        var t = new string((s ?? "").Where(c => !Bad(c)).ToArray()).Trim();
        return t.Length <= max ? t : t[..max] + "…";
    }

    public static string SafeList(IEnumerable<string> items, int maxItems = 3, int max = 40)
    {
        var l = items.ToList();
        return string.Join(", ", l.Take(maxItems).Select(x => Safe(x, max))) + (l.Count > maxItems ? ", …" : "");
    }
}

public sealed record ExportCheck(bool Ok, string Reason, int Rows, DateTime? FirstUtc, DateTime? LastUtc, IReadOnlyList<string> Leagues);
