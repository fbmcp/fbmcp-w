// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Fbmcp.Pipeline;

/// <summary>One worksheet of a workbook: its name and its part in the zip.</summary>
internal sealed record XlsxSheet(string Name, string Part);

/// <summary>
/// Reads an Excel workbook (.xlsx, Office Open XML) and writes each worksheet as CSV, for
/// extract.kind xlsx (docs/features/extraction.md). Only cell values are read: the cached
/// value of a formula, the text of a shared or inline string, TRUE or FALSE, an error's text.
/// Numbers with a date format become ISO 8601 text. Blank rows are left out; the first row
/// left is the header, and every row has at least as many fields as the header.
/// </summary>
internal sealed class XlsxWorkbook : IDisposable
{
    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const int ChunkChars = 1 << 19;

    private static readonly XmlReaderSettings XmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
    };

    private readonly ZipArchive _zip;
    private readonly bool _date1904;
    private readonly string? _sharedStringsPart;
    private readonly string? _stylesPart;
    private List<string>? _sharedStrings;
    private bool[]? _dateStyles;

    private XlsxWorkbook(ZipArchive zip)
    {
        _zip = zip;
        string workbookPart = FindRelated(zip, "", "_rels/.rels", "/officeDocument").FirstOrDefault() ?? "xl/workbook.xml";
        string folder = workbookPart.Contains('/') ? workbookPart[..(workbookPart.LastIndexOf('/') + 1)] : "";
        string rels = $"{folder}_rels/{workbookPart[folder.Length..]}.rels";
        Dictionary<string, (string Type, string Target)> targets = Relationships(zip, folder, rels);
        _sharedStringsPart = targets.Values.FirstOrDefault(t => t.Type.EndsWith("/sharedStrings", StringComparison.Ordinal)).Target;
        _stylesPart = targets.Values.FirstOrDefault(t => t.Type.EndsWith("/styles", StringComparison.Ordinal)).Target;

        var sheets = new List<XlsxSheet>();
        using XmlReader r = OpenPart(workbookPart) ?? throw new InvalidDataException($"the workbook part {workbookPart} is missing");
        while (r.Read())
        {
            if (r.NodeType != XmlNodeType.Element) continue;
            if (r.LocalName == "workbookPr")
            {
                string? v = r.GetAttribute("date1904");
                _date1904 = v is "1" or "true";
            }
            else if (r.LocalName == "sheet")
            {
                string name = r.GetAttribute("name") ?? "";
                string? id = r.GetAttribute("id", RelNs);
                // Chart sheets have no cells; only worksheets are read.
                if (id is not null && targets.TryGetValue(id, out var t) && t.Type.EndsWith("/worksheet", StringComparison.Ordinal))
                {
                    sheets.Add(new XlsxSheet(name, t.Target));
                }
            }
        }
        Sheets = sheets;
    }

    /// <summary>The worksheets, in workbook order. Hidden sheets are included.</summary>
    public IReadOnlyList<XlsxSheet> Sheets { get; }

    public static XlsxWorkbook Open(string path, bool decimalComma = false)
    {
        ZipArchive zip = ZipFile.OpenRead(path);
        try
        {
            return new XlsxWorkbook(zip) { _decimalComma = decimalComma };
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    private bool _decimalComma;

    public void Dispose() => _zip.Dispose();

    /// <summary>
    /// Writes <paramref name="sheet"/> as UTF-8 CSV and hands it to <paramref name="sink"/> in
    /// pieces of about 1 MB. Stops when the sink returns false.
    /// </summary>
    public void WriteCsv(XlsxSheet sheet, Func<ReadOnlyMemory<byte>, bool> sink, int skipRows = 0)
    {
        List<string> strings = _sharedStrings ??= ReadSharedStrings();
        bool[] dateStyles = _dateStyles ??= ReadDateStyles();
        using XmlReader r = OpenPart(sheet.Part) ?? throw new InvalidDataException($"the sheet part {sheet.Part} is missing");

        var csv = new StringBuilder(ChunkChars + 4096);
        var row = new List<string>();
        int width = -1;
        int skipped = 0;
        bool Flush(bool force)
        {
            if (csv.Length == 0 || (!force && csv.Length < ChunkChars)) return true;
            byte[] bytes = Encoding.UTF8.GetBytes(csv.ToString());
            csv.Clear();
            return sink(bytes);
        }

        while (r.Read())
        {
            if (r.NodeType != XmlNodeType.Element || r.LocalName != "row") continue;
            row.Clear();
            if (!r.IsEmptyElement)
            {
                ReadRow(r, row, strings, dateStyles);
            }
            if (row.TrueForAll(v => v.Length == 0)) continue;
            if (skipped < skipRows)
            {
                skipped++;
                continue;
            }
            if (width < 0) width = row.Count;
            while (row.Count < width) row.Add("");
            AppendCsvLine(csv, row);
            if (!Flush(force: false)) return;
        }
        Flush(force: true);
    }

    private void ReadRow(XmlReader r, List<string> row, List<string> strings, bool[] dateStyles)
    {
        int depth = r.Depth;
        while (r.Read() && r.Depth > depth)
        {
            if (r.NodeType != XmlNodeType.Element || r.LocalName != "c") continue;
            int column = ColumnIndex(r.GetAttribute("r")) ?? row.Count;
            string type = r.GetAttribute("t") ?? "n";
            int style = int.TryParse(r.GetAttribute("s"), NumberStyles.None, CultureInfo.InvariantCulture, out int s) ? s : 0;
            string? raw = null;
            string? inline = null;
            if (!r.IsEmptyElement)
            {
                int cellDepth = r.Depth;
                while (r.Read() && r.Depth > cellDepth)
                {
                    if (r.NodeType != XmlNodeType.Element) continue;
                    if (r.LocalName == "v") raw = r.ReadElementContentAsString();
                    else if (r.LocalName == "is") inline = ReadRichText(r);
                    if (r.Depth <= cellDepth) break;
                }
            }
            string value = type switch
            {
                "s" => int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int i) && (uint)i < (uint)strings.Count
                    ? strings[i] : "",
                "inlineStr" => inline ?? raw ?? "",
                "b" => raw == "1" ? "TRUE" : raw == "0" ? "FALSE" : raw ?? "",
                "n" when raw is not null && (uint)style < (uint)dateStyles.Length && dateStyles[style] => DateText(raw),
                // Number cells are stored with a point; written as the workflow's other numbers are.
                "n" when _decimalComma => raw?.Replace('.', ',') ?? "",
                _ => raw ?? "",
            };
            while (row.Count < column) row.Add("");
            if (column < row.Count) row[column] = value;
            else row.Add(value);
        }
    }

    /// <summary>The zero-based column of a cell reference such as "AB12". Null when there is none.</summary>
    internal static int? ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        int col = 0;
        int i = 0;
        for (; i < reference.Length && char.IsAsciiLetter(reference[i]); i++)
        {
            col = col * 26 + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
            if (col > 16384) return null;
        }
        return i == 0 ? null : col - 1;
    }

    /// <summary>An Excel date serial as ISO 8601: a date, a time of day, or both.</summary>
    internal string DateText(string raw) => DateText(raw, _date1904);

    internal static string DateText(string raw, bool date1904)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double serial) || serial < 0 || serial > 2958466)
        {
            return raw;
        }
        long ms = (long)Math.Round(serial * 86_400_000d);
        long days = ms / 86_400_000;
        long timeMs = ms % 86_400_000;
        if (!date1904 && days == 0 && timeMs != 0)
        {
            return TimeText(timeMs);
        }
        // The 1900 system counts a 29 February 1900 that never was: serials from 61 on are one day ahead.
        DateTime epoch = date1904 ? new DateTime(1904, 1, 1) : days >= 61 ? new DateTime(1899, 12, 30) : new DateTime(1899, 12, 31);
        DateTime date = epoch.AddDays(days);
        string day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return timeMs == 0 ? day : $"{day}T{TimeText(timeMs)}";
    }

    private static string TimeText(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        string text = t.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        return t.Milliseconds == 0 ? text : $"{text}.{t.Milliseconds:000}";
    }

    internal static void AppendCsvLine(StringBuilder csv, List<string> row)
    {
        for (int i = 0; i < row.Count; i++)
        {
            if (i > 0) csv.Append(',');
            string v = row[i];
            if (v.AsSpan().IndexOfAny(",\"\r\n") < 0)
            {
                csv.Append(v);
                continue;
            }
            csv.Append('"').Append(v.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }
        csv.Append('\n');
    }

    private List<string> ReadSharedStrings()
    {
        var strings = new List<string>();
        if (_sharedStringsPart is null) return strings;
        using XmlReader? r = OpenPart(_sharedStringsPart);
        if (r is null) return strings;
        while (r.Read())
        {
            if (r.NodeType == XmlNodeType.Element && r.LocalName == "si")
            {
                strings.Add(r.IsEmptyElement ? "" : ReadRichText(r));
            }
        }
        return strings;
    }

    /// <summary>The text of an si or is element: every t, without phonetic runs (rPh).</summary>
    private static string ReadRichText(XmlReader r)
    {
        int depth = r.Depth;
        var text = new StringBuilder();
        while (r.Read() && r.Depth > depth)
        {
            if (r.NodeType != XmlNodeType.Element) continue;
            if (r.LocalName == "rPh")
            {
                r.Skip();
                if (r.Depth <= depth) break;
                continue;
            }
            if (r.LocalName == "t")
            {
                text.Append(r.ReadElementContentAsString());
                if (r.Depth <= depth) break;
            }
        }
        return text.ToString();
    }

    /// <summary>For each cell style (cellXfs index), whether its number format shows a date or time.</summary>
    private bool[] ReadDateStyles()
    {
        if (_stylesPart is null) return [];
        using XmlReader? r = OpenPart(_stylesPart);
        if (r is null) return [];
        var custom = new Dictionary<int, string>();
        var styles = new List<bool>();
        bool inCellXfs = false;
        int cellXfsDepth = 0;
        while (r.Read())
        {
            if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "cellXfs") inCellXfs = false;
            if (r.NodeType != XmlNodeType.Element) continue;
            if (r.LocalName == "numFmt"
                && int.TryParse(r.GetAttribute("numFmtId"), NumberStyles.None, CultureInfo.InvariantCulture, out int fmtId))
            {
                custom[fmtId] = r.GetAttribute("formatCode") ?? "";
            }
            else if (r.LocalName == "cellXfs" && !r.IsEmptyElement)
            {
                inCellXfs = true;
                cellXfsDepth = r.Depth;
            }
            else if (inCellXfs && r.LocalName == "xf" && r.Depth == cellXfsDepth + 1)
            {
                int id = int.TryParse(r.GetAttribute("numFmtId"), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;
                styles.Add(custom.TryGetValue(id, out string? code) ? IsDateFormat(code) : IsBuiltInDate(id));
            }
        }
        return [.. styles];
    }

    /// <summary>Built-in number formats that show a date or a time (ECMA-376 18.8.30, with the East Asian ones).</summary>
    internal static bool IsBuiltInDate(int id) => id is (>= 14 and <= 22) or (>= 27 and <= 36) or (>= 45 and <= 47) or (>= 50 and <= 58);

    /// <summary>Whether a format code shows a date or time: a d, m, y, h or s outside quotes, brackets and escapes.</summary>
    internal static bool IsDateFormat(string code)
    {
        code = code.Replace("general", "", StringComparison.OrdinalIgnoreCase);
        // Only the first section counts: the one positive numbers use.
        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];
            switch (c)
            {
                case ';':
                    return false;
                case '"':
                    int close = code.IndexOf('"', i + 1);
                    if (close < 0) return false;
                    i = close;
                    break;
                case '\\' or '_' or '*':
                    i++;
                    break;
                case '[':
                    int end = code.IndexOf(']', i + 1);
                    if (end < 0) return false;
                    // Elapsed time ([h], [mm], [ss]) is a time; colors and locales are not.
                    string inner = code[(i + 1)..end].ToLowerInvariant();
                    if (inner.Length > 0 && inner.All(ch => ch is 'h' or 'm' or 's')) return true;
                    i = end;
                    break;
                default:
                    if (char.ToLowerInvariant(c) is 'd' or 'm' or 'y' or 'h' or 's') return true;
                    break;
            }
        }
        return false;
    }

    private XmlReader? OpenPart(string part)
    {
        ZipArchiveEntry? entry = _zip.GetEntry(part);
        return entry is null ? null : XmlReader.Create(entry.Open(), XmlSettings);
    }

    private static IEnumerable<string> FindRelated(ZipArchive zip, string folder, string rels, string typeSuffix) =>
        Relationships(zip, folder, rels).Values.Where(t => t.Type.EndsWith(typeSuffix, StringComparison.Ordinal)).Select(t => t.Target);

    /// <summary>A rels part's relationships by id, with each target as a zip entry name.</summary>
    private static Dictionary<string, (string Type, string Target)> Relationships(ZipArchive zip, string folder, string rels)
    {
        var map = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        ZipArchiveEntry? entry = zip.GetEntry(rels);
        if (entry is null) return map;
        using XmlReader r = XmlReader.Create(entry.Open(), XmlSettings);
        while (r.Read())
        {
            if (r.NodeType != XmlNodeType.Element || r.LocalName != "Relationship") continue;
            if (r.GetAttribute("TargetMode") == "External") continue;
            string? id = r.GetAttribute("Id");
            string? target = r.GetAttribute("Target");
            if (id is null || target is null) continue;
            map[id] = (r.GetAttribute("Type") ?? "", PartName(folder, target));
        }
        return map;
    }

    /// <summary>A relationship target as a zip entry name: absolute ("/xl/...") or relative to <paramref name="folder"/>.</summary>
    internal static string PartName(string folder, string target)
    {
        string path = target.StartsWith('/') ? target[1..] : folder + target;
        var parts = new List<string>();
        foreach (string p in path.Split('/'))
        {
            if (p is "" or ".") continue;
            if (p == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(p);
        }
        return string.Join('/', parts);
    }
}
