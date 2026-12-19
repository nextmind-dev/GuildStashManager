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
