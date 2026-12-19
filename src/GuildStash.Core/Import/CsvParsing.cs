using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GuildStash.Core.Import;

public static class CsvText
{
    /// <summary>Decode bytes: BOM-aware, then strict UTF-8, then Windows-1250 (Polish Excel exports).</summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1250).GetString(bytes);
        }
    }

    public static char DetectSeparator(string text)
    {
        var first = text.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.Length > 0) ?? "";
        if (first.StartsWith("sep=", StringComparison.OrdinalIgnoreCase) && first.Length >= 5) return first[4];
        var best = ','; var bestN = 0;
        foreach (var c in new[] { ',', ';', '\t', '|' })
        {
            int n = 0; bool q = false;
            foreach (var ch in first) { if (ch == '"') q = !q; else if (ch == c && !q) n++; }
            if (n > bestN) { best = c; bestN = n; }
        }
        return best;
    }

    /// <summary>RFC 4180 parser (quoted fields, escaped quotes, embedded newlines).</summary>
    public static List<string[]> Parse(string text, char sep)
    {
        var rows = new List<string[]>();
        var row = new List<string>(); var sb = new StringBuilder(); bool q = false, any = false;
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (q)
            {
                if (c == '"') { if (i + 1 < text.Length && text[i + 1] == '"') { sb.Append('"'); i++; } else q = false; }
                else sb.Append(c);
            }
            else if (c == '"') { q = true; any = true; }
            else if (c == sep) { row.Add(sb.ToString()); sb.Clear(); any = true; }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                if (any || sb.Length > 0 || row.Count > 0) { row.Add(sb.ToString()); rows.Add(row.ToArray()); }
                row.Clear(); sb.Clear(); any = false;
            }
            else { sb.Append(c); any = true; }
        }
        if (any || sb.Length > 0 || row.Count > 0) { row.Add(sb.ToString()); rows.Add(row.ToArray()); }
        return rows;
    }
}

public static partial class ValueParsers
{
    public static OpAction ParseAction(string s)
    {
        var t = s.Trim().ToLowerInvariant();
        if (t.Length == 0) return OpAction.Unknown;
        if (t.Contains("modif") || t.Contains("zmien")) return OpAction.Modified;
        if (t.Contains("remov") || t.Contains("withdr") || t.Contains("took") || t.Contains("take") || t.Contains("usun") || t.Contains("zabra") || t.Contains("pobra") || t == "-") return OpAction.Removed;
        if (t.Contains("add") || t.Contains("depos") || t.Contains("dodan") || t.Contains("dodaj") || t.Contains("wrzu") || t == "+") return OpAction.Added;
        return OpAction.Unknown;
    }

    /// <summary>"1,234" -> 1234, "27.2K" -> 27200 (approximate), "2M" -> 2,000,000. Unparseable -> null.</summary>
    public static (long? Value, bool Approx) ParseQuantity(string s)
    {
        var t = s.Trim().Replace(" ", "").Replace(" ", "");
        if (t.Length == 0) return (null, false);
        var m = Suffixed().Match(t);
        if (m.Success && double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return ((long)Math.Round(d * (char.ToUpperInvariant(m.Groups[2].Value[0]) == 'K' ? 1_000 : 1_000_000)), true);
        t = t.Replace(",", "").Replace("+", "");
        return long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? (v, false) : (null, false);
    }

    /// <summary>Only an explicit "5x Name" / "5 × Name" prefix is treated as a quantity; nothing is guessed.</summary>
    public static (string Name, long? Qty) SplitLeadingQuantity(string item)
    {
        var m = LeadingQty().Match(item.Trim());
        return m.Success ? (m.Groups[2].Value.Trim(), long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)) : (item.Trim(), null);
    }

    public static int? ParseInt(string s) => int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    [GeneratedRegex(@"^([\d.,]+)([kKmM])$")] private static partial Regex Suffixed();
    [GeneratedRegex(@"^(\d{1,9})\s*[x×]\s+(.+)$")] private static partial Regex LeadingQty();
}

/// <summary>Date parsing with per-file day/month order detection. Without an offset the value is read in <c>assumedOffset</c>.</summary>
public sealed partial class DateParser
{
    private readonly TimeSpan _offset;
    public bool DayFirst { get; }
    public bool Ambiguous { get; }

    public DateParser(IEnumerable<string> samples, TimeSpan assumedOffset)
    {
        _offset = assumedOffset;
        bool dayFirst = false, monthFirst = false, anyNumeric = false;
        foreach (var s in samples)
        {
            var m = Numeric().Match(s.Trim());
            if (!m.Success) continue;
            anyNumeric = true;
            int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value);
            if (a > 12) dayFirst = true; if (b > 12) monthFirst = true;
        }
        DayFirst = dayFirst || (!monthFirst);          // default: day-first (dot dates are day-first in practice)
        Ambiguous = anyNumeric && !dayFirst && !monthFirst;
    }

    public (DateTime? Utc, bool Exact) Parse(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0) return (null, false);
        if (long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            if (n > 100_000_000_000) return (DateTimeOffset.FromUnixTimeMilliseconds(n).UtcDateTime, true);
            if (n > 1_000_000_000) return (DateTimeOffset.FromUnixTimeSeconds(n).UtcDateTime, true);
            return (null, false);
        }
        var inv = CultureInfo.InvariantCulture;
        if (Iso().IsMatch(s))
        {
            if (DateTimeOffset.TryParse(s, inv, DateTimeStyles.AssumeUniversal, out var iso) && HasZone(s))
                return (iso.UtcDateTime, true);
            if (DateTime.TryParse(s, inv, DateTimeStyles.None, out var local))
                return (ToUtc(local), s.Contains(':'));
        }
        var m = Numeric().Match(s);
        if (m.Success)
        {
            int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value), y = int.Parse(m.Groups[3].Value);
            if (y < 100) y += 2000;
            int day = DayFirst ? a : b, month = DayFirst ? b : a;
            if (month is < 1 or > 12 || day is < 1 or > 31) return (null, false);
            var rest = s[m.Length..].Trim();
            var t = TimeSpan.Zero; bool exact = false;
            if (rest.Length > 0)
            {
                if (!DateTime.TryParse(rest, inv, DateTimeStyles.None, out var tp)) return (null, false);
                t = tp.TimeOfDay; exact = true;
            }
            try { return (ToUtc(new DateTime(y, month, day) + t), exact); } catch (ArgumentOutOfRangeException) { return (null, false); }
        }
        if (DateTimeOffset.TryParse(s, inv, DateTimeStyles.AssumeUniversal, out var any)) return (any.UtcDateTime, s.Contains(':'));
        return (null, false);
    }

    private DateTime ToUtc(DateTime unspecified) => DateTime.SpecifyKind(unspecified - _offset, DateTimeKind.Utc);
    private static bool HasZone(string s) => s.EndsWith('Z') || ZoneSuffix().IsMatch(s);

    [GeneratedRegex(@"^(\d{1,2})[./-](\d{1,2})[./-](\d{2,4})")] private static partial Regex Numeric();
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}")] private static partial Regex Iso();
    [GeneratedRegex(@"[+-]\d{2}:?\d{2}$")] private static partial Regex ZoneSuffix();
}
