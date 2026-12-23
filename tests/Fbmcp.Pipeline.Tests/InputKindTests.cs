// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Text;

namespace Fbmcp.Pipeline.Tests;

/// <summary>extract.kind file and xlsx: inputs fbme never reads (docs/features/extraction.md).</summary>
public sealed class InputKindTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private const string CsvParse = """{ "parser": "csv", "settings": { "time_keys": "Date" } }""";

    /// <summary>A minimal workbook: shared strings, one date style (numFmtId 14) and the given sheets.</summary>
    internal static string Workbook(string path, bool date1904 = false, params (string Name, string Rows)[] sheets)
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var parts = new Dictionary<string, string>
        {
            ["_rels/.rels"] = $"""<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{rel}/officeDocument" Target="xl/workbook.xml"/></Relationships>""",
            ["xl/sharedStrings.xml"] = $"""<sst xmlns="{main}"><si><t>Name</t></si><si><t>Date</t></si><si><r><t>Ana </t></r><r><t>"Bo", Jr</t></r><rPh><t>x</t></rPh></si></sst>""",
            ["xl/styles.xml"] = $"""<styleSheet xmlns="{main}"><numFmts count="1"><numFmt numFmtId="164" formatCode="dd/mm/yyyy hh:mm"/></numFmts><cellXfs count="3"><xf numFmtId="0"/><xf numFmtId="14"/><xf numFmtId="164"/></cellXfs></styleSheet>""",
        };
        var sheetXml = new StringBuilder();
        var rels = new StringBuilder();
        for (int i = 0; i < sheets.Length; i++)
        {
            sheetXml.Append(System.Globalization.CultureInfo.InvariantCulture, $"""<sheet name="{sheets[i].Name}" sheetId="{i + 1}" r:id="rId{i + 1}"/>""");
            rels.Append(System.Globalization.CultureInfo.InvariantCulture, $"""<Relationship Id="rId{i + 1}" Type="{rel}/worksheet" Target="worksheets/sheet{i + 1}.xml"/>""");
            parts[$"xl/worksheets/sheet{i + 1}.xml"] = $"""<worksheet xmlns="{main}"><sheetData>{sheets[i].Rows}</sheetData></worksheet>""";
        }
        rels.Append($"""<Relationship Id="rS" Type="{rel}/sharedStrings" Target="sharedStrings.xml"/><Relationship Id="rT" Type="{rel}/styles" Target="/xl/styles.xml"/>""");
        parts["xl/workbook.xml"] = $"""<workbook xmlns="{main}" xmlns:r="{rel}"><workbookPr{(date1904 ? " date1904=\"1\"" : "")}/><sheets>{sheetXml}</sheets></workbook>""";
        parts["xl/_rels/workbook.xml.rels"] = $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">{rels}</Relationships>""";
        using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach ((string name, string xml) in parts)
            {
                using Stream s = zip.CreateEntry(name).Open();
                s.Write(Encoding.UTF8.GetBytes(xml));
            }
        }
        return path;
    }

    private const string Students = """
        <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c><c r="C1" t="inlineStr"><is><t>Score</t></is></c><c r="D1" t="inlineStr"><is><t>Passed</t></is></c></row>
        <row r="2"/>
        <row r="3"><c r="A3" t="s"><v>2</v></c><c r="B3" s="1"><v>45915</v></c><c r="C3"><v>12.5</v></c><c r="D3" t="b"><v>1</v></c></row>
        <row r="4"><c r="A4" t="str"><f>"x"</f><v>Cy</v></c><c r="B4" s="2"><v>45915.385416666664</v></c><c r="D4" t="e"><v>#N/A</v></c></row>
        """;

    private static string Csv(string path, string sheet = "Students")
    {
        using XlsxWorkbook book = XlsxWorkbook.Open(path);
        var bytes = new MemoryStream();
        book.WriteCsv(book.Sheets.Single(s => s.Name == sheet), chunk =>
        {
            bytes.Write(chunk.Span);
            return true;
        });
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    [Fact]
    public void Number_cells_are_written_with_the_workflows_decimal_mark()
    {
        string path = Workbook(_fx.Input("amounts.xlsx"), sheets: ("A",
            """<row r="1"><c r="A1" t="inlineStr"><is><t>n</t></is></c></row><row r="2"><c r="A2"><v>1.234</v></c></row>"""));
        using XlsxWorkbook book = XlsxWorkbook.Open(path, decimalComma: true);
        var bytes = new MemoryStream();

        book.WriteCsv(book.Sheets.Single(), chunk =>
        {
            bytes.Write(chunk.Span);
            return true;
        });

        Assert.Contains("1,234", Encoding.UTF8.GetString(bytes.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public void A_sheet_becomes_csv_with_dates_quotes_and_gaps()
    {
        string book = Workbook(_fx.Input("school.xlsx"), sheets: ("Students", Students));

        Assert.Equal(
            "Name,Date,Score,Passed\n" +
            "\"Ana \"\"Bo\"\", Jr\",2025-09-15,12.5,TRUE\n" +
            "Cy,2025-09-15T09:15:00,,#N/A\n",
            Csv(book));
    }

    [Fact]
    public void Sheets_are_listed_in_order_and_chart_sheets_are_left_out()
    {
        string book = Workbook(_fx.Input("two.xlsx"), sheets: [("B", "<row/>"), ("A", "<row/>")]);

        using XlsxWorkbook wb = XlsxWorkbook.Open(book);
        Assert.Equal(["B", "A"], wb.Sheets.Select(s => s.Name));
        Assert.Equal("xl/worksheets/sheet1.xml", wb.Sheets[0].Part);
    }

    [Theory]
    [InlineData("45915", false, "2025-09-15")]
    [InlineData("45915.5", false, "2025-09-15T12:00:00")]
    [InlineData("0.25", false, "06:00:00")]
    [InlineData("1", false, "1900-01-01")]
    [InlineData("59", false, "1900-02-28")]
    [InlineData("61", false, "1900-03-01")]
    [InlineData("0", true, "1904-01-01")]
    [InlineData("44453", true, "2025-09-15")]
    [InlineData("45915.0000115740", false, "2025-09-15T00:00:01")]
    [InlineData("45915.5000005787", false, "2025-09-15T12:00:00.050")]
    [InlineData("not a number", false, "not a number")]
    public void Date_serials_become_iso_text(string serial, bool date1904, string expected) =>
        Assert.Equal(expected, XlsxWorkbook.DateText(serial, date1904));

    [Theory]
    [InlineData("dd/mm/yyyy", true)]
    [InlineData("h:mm AM/PM", true)]
    [InlineData("[h]:mm:ss", true)]
    [InlineData("[Red]0.00", false)]
    [InlineData("General", false)]
    [InlineData("0.00E+00", false)]
    [InlineData("\"days\" 0", false)]
    [InlineData("#,##0;[Red]-#,##0", false)]
    [InlineData("[$-409]mmmm d, yyyy", true)]
    public void Date_formats_are_told_from_number_formats(string code, bool date) =>
        Assert.Equal(date, XlsxWorkbook.IsDateFormat(code));

    [Theory]
    [InlineData("A1", 0)]
    [InlineData("Z9", 25)]
    [InlineData("AA10", 26)]
    [InlineData("XFD1", 16383)]
    [InlineData("12", null)]
    [InlineData(null, null)]
    public void Cell_references_give_the_column(string? reference, int? column) =>
        Assert.Equal(column, XlsxWorkbook.ColumnIndex(reference));

    [Theory]
    [InlineData("xl/", "worksheets/sheet1.xml", "xl/worksheets/sheet1.xml")]
    [InlineData("xl/", "/xl/styles.xml", "xl/styles.xml")]
    [InlineData("xl/", "../docProps/app.xml", "docProps/app.xml")]
    [InlineData("xl/", "../../../../etc/passwd", "etc/passwd")]
    public void Relationship_targets_stay_inside_the_zip(string folder, string target, string part) =>
        Assert.Equal(part, XlsxWorkbook.PartName(folder, target));

    [Fact]
    public void A_plain_file_is_parsed_as_it_is()
    {
        string path = _fx.Input("grades.csv");
        File.WriteAllText(path, "Date,Name\n15/09/2025,Ana\n16/09/2025,Bo\n");
        var wf = _fx.Workflow("""{ "kind": "file" }""",
            """{ "parser": "csv", "settings": { "time_keys": "Date", "date_order": "dmy" } }""", attributes: """[ "Name" ]""");

        RunResult r = _fx.Run(wf, [path]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error + string.Join("; ", r.Files.Select(f => f.Error)));
        FileResult f = Assert.Single(r.Files);
        Assert.Equal(FileRoute.File, f.Route);
        Assert.Equal(path, f.Archive);
        Assert.Equal("grades.csv", f.Path);
        Assert.Equal(2UL, r.Report!.RowsOut);
        Assert.Equal(["grades.csv,2,Ana", "grades.csv,3,Bo"], _fx.CsvRows());
    }

    [Fact]
    public void Each_selected_sheet_of_a_workbook_is_one_file()
    {
        string book = Workbook(_fx.Input("school.xlsx"), sheets: [("Students", Students), ("Notes", Students), ("Other", Students)]);
        var wf = _fx.Workflow("""{ "kind": "xlsx", "sheets": [ "st*", "notes" ] }""", CsvParse, attributes: """[ "Name", "Passed" ]""");

        RunResult r = _fx.Run(wf, [book]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error + string.Join("; ", r.Files.Select(f => f.Error)));
        Assert.Equal(["Notes", "Students"], r.Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.All(r.Files, f => Assert.Equal(FileRoute.Stream, f.Route));
        Assert.Equal(4UL, r.Report!.RowsOut);
        Assert.Contains("Students,2,Ana \"Bo\", Jr,TRUE", _fx.CsvRows());
    }

    [Fact]
    public void A_broken_workbook_fails_alone()
    {
        string bad = _fx.Input("bad.xlsx");
        File.WriteAllText(bad, "not a zip");
        string good = Workbook(_fx.Input("good.xlsx"), sheets: ("Students", Students));
        var wf = _fx.Workflow("""{ "kind": "xlsx" }""", CsvParse, attributes: """[ "Name" ]""");

        RunResult r = _fx.Run(wf, [bad, good]);

        FileResult failed = r.Files.Single(f => f.Archive == bad);
        Assert.StartsWith("xlsx: ", failed.Error, StringComparison.Ordinal);
        Assert.Equal(2UL, r.Files.Single(f => f.Archive == good).RecordsMatched);
    }
}
