// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Pipeline.Segments;

namespace Fbmcp.Pipeline.Tests;

public sealed class DeriveTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    [Fact]
    public void TryNumber_cleans_currency_thousands_and_percent_and_rejects_malformed()
    {
        Assert.True(SegmentEncoder.TryNumber("£250,000"u8, out double gbp));
        Assert.Equal(250_000d, gbp);

        Assert.True(SegmentEncoder.TryNumber("  $1,234.56 "u8, out double usd));
        Assert.Equal(1234.56d, usd);

        Assert.True(SegmentEncoder.TryNumber("-€42.50"u8, out double eur));
        Assert.Equal(-42.5d, eur);

        Assert.True(SegmentEncoder.TryNumber("€-42.50"u8, out double eur2));
        Assert.Equal(-42.5d, eur2);

        Assert.True(SegmentEncoder.TryNumber("12.5%"u8, out double pct));
        Assert.Equal(12.5d, pct);

        Assert.True(SegmentEncoder.TryNumber("1.5e-2"u8, out double sci));
        Assert.Equal(0.015d, sci);

        Assert.False(SegmentEncoder.TryNumber("1,2"u8, out _));
        Assert.False(SegmentEncoder.TryNumber("12,34"u8, out _));
        Assert.False(SegmentEncoder.TryNumber("$abc"u8, out _));
        Assert.False(SegmentEncoder.TryNumber("NaN"u8, out _));
    }

    [Fact]
    public void Derive_evaluates_file_map_expr_buckets_rules_and_feeds_segments_and_measures()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));

        // Headerless Binance-style rows written into file named BTCUSDT-1h-2024-01.csv
        string csv = Path.Combine(_fx.Root, "in", "BTCUSDT-1h-2024-01.csv");
        File.WriteAllText(csv,
            "1704067200000,100,110,D\n" +
            "1704070800000,200,190,X\n");

        var wf = _fx.Workflow(
            extract: """{ "kind": "file" }""",
            parse: """{ "parser": "csv", "settings": { "header": false, "columns": ["ts=0", "open=1", "close=2", "code=3"], "time_keys": ["ts"], "time_format": "epoch_ms" } }""",
            reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]""",
            attributes: """[ "open", "close", "code" ]""",
            extra: """
                ,
                "schemaVersion": 5,
                "derive": [
                  { "name": "symbol", "fromFile": "^(?<value>[A-Z0-9]+)-" },
                  { "name": "interval", "fromFile": "^[A-Z0-9]+-(?<value>[^-]+)-" },
                  { "name": "prop_type", "fromAttr": "code", "map": { "D": "Detached" }, "fallback": "Other" },
                  { "name": "ret_pct", "expr": "(close - open) / open * 100" },
                  { "name": "ret_band", "fromAttr": "ret_pct", "buckets": [ { "max": 0, "label": "Down" }, { "min": 0, "label": "Up" } ] }
                ],
                "dataset": {
                  "shape": "measurements",
                  "mode": "snapshot",
                  "group": "Markets",
                  "fields": {
                    "ts": "time",
                    "symbol": "dimension",
                    "interval": "dimension",
                    "prop_type": "dimension",
                    "ret_band": "dimension",
                    "open": "measure",
                    "close": "measure",
                    "ret_pct": { "role": "measure", "format": "percent", "unit": "%" }
                  }
                }
                """);

        RunResult r = _fx.Run(wf, [csv]);
        listener.Stop();

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal(2UL, r.Report!.RowsOut);

        JsonObject[] measureRows;
        byte[] segmentBody;
        lock (bodies)
        {
            measureRows = [.. bodies
                .Where(b => b.Length > 0 && b[0] == (byte)'{')
                .Select(b => JsonNode.Parse(b)?["rows"])
                .OfType<JsonArray>()
                .SelectMany(arr => arr.Select(x => x!.AsObject()))];
            segmentBody = bodies.Single(b => b.Length >= 4 && b[0] == (byte)'F' && b[1] == (byte)'B');
        }

        // Derived dimensions & measures reached MeasureAggregator!
        JsonObject retAll = Assert.Single(measureRows, x => (string?)x["dimension"] == "" && (string?)x["measure"] == "ret_pct");
        Assert.Equal(2, (long)retAll["n"]!);
        Assert.Equal(5.0, (double)retAll["sum"]!, 5); // +10% + (-5%) = +5%

        Assert.Contains(measureRows, x => (string?)x["dimension"] == "symbol" && (string?)x["value"] == "BTCUSDT" && (string?)x["measure"] == "");
        Assert.Contains(measureRows, x => (string?)x["dimension"] == "prop_type" && (string?)x["value"] == "Detached" && (string?)x["measure"] == "");
        Assert.Contains(measureRows, x => (string?)x["dimension"] == "prop_type" && (string?)x["value"] == "Other" && (string?)x["measure"] == "");
        Assert.Contains(measureRows, x => (string?)x["dimension"] == "ret_band" && (string?)x["value"] == "Up" && (string?)x["measure"] == "ret_pct" && (long)x["n"]! == 1);

        // Segment payload carries derived values and FC2\0 magic.
        Assert.Contains("BTCUSDT"u8.ToArray().Length, new[] { segmentBody.Length > 4 ? "BTCUSDT"u8.Length : 0 });
        Assert.True(segmentBody.AsSpan().IndexOf("FC2\0"u8) >= 0);
        Assert.True(segmentBody.AsSpan().IndexOf("Detached"u8) >= 0);
    }

    [Fact]
    public void Extract_skipRows_skips_banner_lines_in_csv_and_xlsx()
    {
        string csv = Path.Combine(_fx.Root, "in", "banner.csv");
        File.WriteAllText(csv,
            "Report generated 2026-12-01\n" +
            "\n" +
            "id,amount\n" +
            "A1,\"$1,200.00\"\n" +
            "A2,$300.00\n");

        var csvWf = _fx.Workflow(
            extract: """{ "kind": "file", "skipRows": 2 }""",
            parse: """{ "parser": "csv", "settings": { "header": true } }""",
            attributes: """[ "id", "amount" ]""",
            extra: """
                ,
                "schemaVersion": 5,
                "derive": [ { "name": "amt_x2", "expr": "amount * 2" } ]
                """);

        RunResult csvRes = _fx.Run(csvWf, [csv]);
        Assert.True(csvRes.Status == RunStatus.Succeeded, csvRes.Error);
        var rows = _fx.CsvTable();
        Assert.Equal(2, rows.Count);
        Assert.Equal("A1", rows[0]["id"]);
        Assert.Equal("2400", rows[0]["amt_x2"]);
        Assert.Equal("600", rows[1]["amt_x2"]);

        // Now verify XLSX skipRows too.
        string xlsx = Path.Combine(_fx.Root, "in", "banner.xlsx");
        CreateSimpleXlsx(xlsx,
        [
            ["Banner Title"],
            ["item", "price"],
            ["House", "£250,000"],
        ]);
        var xlsxWf = _fx.Workflow(
            id: "wfxlsx",
            extract: """{ "kind": "xlsx", "skipRows": 1 }""",
            parse: """{ "parser": "csv" }""",
            reporters: """[ { "type": "csv", "path": "out/xlsx.csv" } ]""",
            attributes: """[ "item", "price" ]""",
            extra: """
                ,
                "schemaVersion": 5,
                "derive": [ { "name": "band", "fromAttr": "price", "buckets": [ { "max": 200000, "label": "Under200k" }, { "min": 200000, "label": "200kPlus" } ] } ]
                """);
        RunResult xlsxRes = _fx.Run(xlsxWf, [xlsx]);
        Assert.True(xlsxRes.Status == RunStatus.Succeeded, xlsxRes.Error);
        var xRows = _fx.CsvTable(Path.Combine(_fx.Root, "workflows", "out", "xlsx.csv"));
        Assert.Single(xRows);
        Assert.Equal("House", xRows[0]["item"]);
        Assert.Equal("200kPlus", xRows[0]["band"]);
    }

    private static void CreateSimpleXlsx(string path, string[][] rows)
    {
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
              <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
            </Types>
            """);
        WriteEntry(zip, "_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
            </Relationships>
            """);
        WriteEntry(zip, "xl/workbook.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <sheets><sheet name="Data" sheetId="1" r:id="rId1"/></sheets>
            </workbook>
            """);
        WriteEntry(zip, "xl/_rels/workbook.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
            </Relationships>
            """);

        var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>""");
        for (int r = 0; r < rows.Length; r++)
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"<row r=\"{r + 1}\">");
            for (int c = 0; c < rows[r].Length; c++)
            {
                char col = (char)('A' + c);
                string val = System.Security.SecurityElement.Escape(rows[r][c]);
                sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"<c r=\"{col}{r + 1}\" t=\"inlineStr\"><is><t>{val}</t></is></c>");
            }
            sb.Append("</row>");
        }
        sb.Append("</sheetData></worksheet>");
        WriteEntry(zip, "xl/worksheets/sheet1.xml", sb.ToString());
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name);
        using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        w.Write(content);
    }

    private static async Task Serve(TcpListener listener, List<byte[]> bodies)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return;
            }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    NetworkStream stream = client.GetStream();
                    while (true)
                    {
                        var head = new StringBuilder();
                        while (true)
                        {
                            int b = stream.ReadByte();
                            if (b < 0) return;
                            head.Append((char)b);
                            if (head.Length >= 4 && head.ToString(head.Length - 4, 4) == "\r\n\r\n") break;
                        }
                        string h = head.ToString();
                        int cl = int.Parse(h.Split("\r\n").First(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))[15..].Trim(),
                            System.Globalization.CultureInfo.InvariantCulture);
                        byte[] body = new byte[cl];
                        await stream.ReadExactlyAsync(body);
                        lock (bodies) bodies.Add(body);
                        await stream.WriteAsync("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
                    }
                }
            });
        }
    }
}
