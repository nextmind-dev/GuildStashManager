using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace GuildStash.Core.Analysis;

public sealed record XlsxSheet(string Name, IReadOnlyList<string> Header, IReadOnlyList<object?[]> Rows);

/// <summary>
/// Minimal .xlsx writer (no dependencies): text cells are stored as inline strings, so a name like "=cmd" can never be evaluated
/// as a formula; numbers stay numbers. One bold header row per sheet.
/// </summary>
public static class XlsxWriter
{
    public static void Write(string path, IReadOnlyList<XlsxSheet> sheets)
    {
        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Add(zip, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
            "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
            string.Concat(sheets.Select((_, i) => $"<Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>")) + "</Types>");
        Add(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        Add(zip, "xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>" +
            string.Concat(sheets.Select((s, i) => $"<sheet name=\"{Esc(SheetName(s.Name, i))}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>")) + "</sheets></workbook>");
        Add(zip, "xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            string.Concat(sheets.Select((_, i) => $"<Relationship Id=\"rId{i + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>")) +
            $"<Relationship Id=\"rId{sheets.Count + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>");
        Add(zip, "xl/styles.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
            "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
            "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills><borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
            "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
            "<cellXfs count=\"2\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/><xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/></cellXfs><cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles></styleSheet>");
        for (int i = 0; i < sheets.Count; i++) Add(zip, $"xl/worksheets/sheet{i + 1}.xml", SheetXml(sheets[i]));
    }

    private static string SheetXml(XlsxSheet s)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        int r = 1;
        sb.Append($"<row r=\"{r++}\">");
        for (int c = 0; c < s.Header.Count; c++) sb.Append($"<c r=\"{Col(c)}1\" s=\"1\" t=\"inlineStr\"><is><t>{Esc(s.Header[c])}</t></is></c>");
        sb.Append("</row>");
        foreach (var row in s.Rows)
        {
            sb.Append($"<row r=\"{r}\">");
            for (int c = 0; c < row.Length; c++)
            {
                var cell = $"{Col(c)}{r}";
                switch (row[c])
                {
                    case null: break;
                    case int or long or short or byte: sb.Append($"<c r=\"{cell}\"><v>{Convert.ToInt64(row[c], CultureInfo.InvariantCulture)}</v></c>"); break;
                    case double d: sb.Append($"<c r=\"{cell}\"><v>{d.ToString("R", CultureInfo.InvariantCulture)}</v></c>"); break;
                    case DateTime dt: sb.Append($"<c r=\"{cell}\" t=\"inlineStr\"><is><t>{dt:yyyy-MM-dd HH:mm:ss}</t></is></c>"); break;
                    default: sb.Append($"<c r=\"{cell}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{Esc(row[c]!.ToString() ?? "")}</t></is></c>"); break;
                }
            }
            sb.Append("</row>"); r++;
        }
        return sb.Append("</sheetData></worksheet>").ToString();
    }

    private static string Col(int i) { var s = ""; for (i++; i > 0; i = (i - 1) / 26) s = (char)('A' + (i - 1) % 26) + s; return s; }
    /// <summary>XML-escapes and drops characters XML 1.0 cannot carry (Excel refuses the whole file otherwise).</summary>
    private static string Esc(string s) => SecurityElement.Escape(new string(s.Where(c => c == '\t' || c == '\n' || c == '\r' || (c >= ' ' && !char.IsSurrogate(c) && c != '\uFFFE' && c != '\uFFFF') || char.IsSurrogate(c)).ToArray())) ?? "";
    private static string SheetName(string n, int i)
    {
        var t = new string(n.Where(c => !"[]:*?/\\".Contains(c)).ToArray()).Trim();
        return t.Length == 0 ? $"Sheet{i + 1}" : t.Length > 31 ? t[..31] : t;
    }
    private static void Add(ZipArchive z, string name, string xml)
    {
        var e = z.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false)); w.Write(xml);
    }
}
