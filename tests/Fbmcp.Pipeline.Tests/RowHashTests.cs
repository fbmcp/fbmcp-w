// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fbmcp.Config.Native;

namespace Fbmcp.Pipeline.Tests;

/// <summary>row_hash and row_simhash (docs/plan.md, 10.3), against the vectors fbmcp-c checks too.</summary>
public sealed partial class RowHashTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    [Fact]
    public void The_shared_vectors_give_the_same_hashes()
    {
        var doc = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "row-hash-vectors.json")))!;
        foreach (JsonObject v in doc["vectors"]!.AsArray().Cast<JsonObject>())
        {
            JsonObject e = v["event"]!.AsObject();
            byte[] attrs = Encoding.UTF8.GetBytes(e["attrs"]!.ToJsonString());
            string file = e["file"]!.GetValue<string>(), raw = e["raw"]!.GetValue<string>(), terminal = e["terminal"]!.GetValue<string>();
            string hash = RowHashes.RowHash(attrs, e["date"]?.GetValue<string>(), file, e["inner"]!.GetValue<string>(),
                e["line"]!.GetValue<long>(), raw, terminal, e["time"]?.GetValue<string>(), e["ts"]?.GetValue<long>());
            long sim = RowHashes.SimHash(attrs, file, raw, terminal);
            Assert.Equal(v["rowHash"]!.GetValue<string>(), hash);
            Assert.Equal(v["rowSimhash"]!.GetValue<string>(), unchecked((ulong)sim).ToString("x16", CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void Every_reported_row_carries_its_details_and_a_hash_that_checks_out()
    {
        string zip = _fx.Zip("a.zip", ("logs/app.log", Fixture.LogLines(3), false));
        var wf = _fx.Workflow(fields: """[ { "name": "level", "path": "$.attrs.level" } ]""");

        RunResult r = WorkflowRunner.Run(new RunRequest { Workflow = wf, Archives = [zip], WorkDir = _fx.WorkDir, InstanceId = "lab-01" });

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        List<Dictionary<string, string>> rows = _fx.CsvTable();
        Assert.Equal(3, rows.Count);
        foreach (Dictionary<string, string> row in rows)
        {
            Assert.Equal("1", row["hash_version"]);
            Assert.Equal("", row["inner_archive"]);
            Assert.Equal("2026-11-29", row["event_date"]);
            byte[] attrs = Encoding.UTF8.GetBytes(row["event_attrs"]);
            Assert.Equal(row["level"], JsonNode.Parse(row["event_attrs"])!["level"]!.GetValue<string>());
            string expected = RowHashes.RowHash(attrs, row["event_date"], row["file"], row["inner_archive"], long.Parse(row["line"], CultureInfo.InvariantCulture),
                row["raw"], row["terminal"], row["event_time"], long.Parse(row["event_ts"], CultureInfo.InvariantCulture));
            Assert.Equal(expected, row["row_hash"]);
            Assert.Equal(RowHashes.SimHash(attrs, row["file"], row["raw"], row["terminal"]).ToString(CultureInfo.InvariantCulture), row["row_simhash"]);
        }
        Assert.Equal(3, rows.Select(x => x["row_hash"]).Distinct().Count());
    }

    [Fact]
    public void Parallel_wave_rows_and_summary_match_reference_hashes()
    {
        string zip = _fx.Zip("big.zip", ("logs/app.log", Fixture.LogLines(300), false));
        var wf = _fx.Workflow(fields: """[ { "name": "level", "path": "$.attrs.level" } ]""");

        RunResult r = WorkflowRunner.Run(new RunRequest { Workflow = wf, Archives = [zip], WorkDir = _fx.WorkDir, InstanceId = "lab-01" });

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        List<Dictionary<string, string>> rows = _fx.CsvTable();
        Assert.Equal(300, rows.Count);
        Assert.Single(r.Summary);
        Assert.Equal(300, r.Summary[0].Matched);
        foreach (Dictionary<string, string> row in rows)
        {
            byte[] attrs = Encoding.UTF8.GetBytes(row["event_attrs"]);
            string expected = RowHashes.RowHash(attrs, row["event_date"], row["file"], row["inner_archive"], long.Parse(row["line"], CultureInfo.InvariantCulture),
                row["raw"], row["terminal"], row["event_time"], long.Parse(row["event_ts"], CultureInfo.InvariantCulture));
            Assert.Equal(expected, row["row_hash"]);
            Assert.Equal(RowHashes.SimHash(attrs, row["file"], row["raw"], row["terminal"]).ToString(CultureInfo.InvariantCulture), row["row_simhash"]);
        }
    }

    [Fact]
    public void Masking_keeps_the_statement_and_drops_what_changes()
    {
        Assert.Equal("<ts> [error] worker-<num>: timeout after <num>s", RowHashes.Mask("2026-11-30T10:00:00Z [ERROR] worker-3: timeout after 30s"));
        Assert.Equal(ReportColumns.Standard.Select(c => c.Name).TakeLast(8),
            ["event_ts", "event_date", "event_time", "event_attrs", "inner_archive", "row_hash", "row_simhash", "hash_version"]);
    }

    [Fact]
    public void Single_pass_mask_and_tokenizer_match_regex_reference_on_edge_cases()
    {
        string longGenTrace = string.Join(' ', Enumerable.Range(0, 40).Select(i =>
            $"<Entry seq=\"{10000 + i}\" ts=\"2026-11-30T10:15:{i % 60:D2}.{i:D3}Z\" host=\"10.20.30.{i}\" ptr=\"0x7FF{i:X5}\" guid=\"5f2b1c9e-0a41-4c3e-9d1b-7e2f6a8b9c0d\">msg {i}</Entry>"));

        string[] cases =
        [
            "",
            "   ",
            "plain ascii text without digits",
            "UPPERCASE_WORDS_AND_PUNCTUATION!@#",
            // ISO DateTime
            "2026-11-30T10:00:00Z",
            "2026-11-30 10:00:00",
            "2026-11-30T10:00:00.123456Z",
            "2026-11-30 10:00:00,456+02:00",
            "2026-11-30T10:00:00-0500",
            "2026-11-30T10:00:00+02",
            "2026-11-30T10:00:00.",
            "2026-11-30T10:00:00.Z",
            "2026-11-30t10:00:00z",
            "992026-11-30T10:00:00Z",
            "2026-11-2026-11-30T10:00:00Z",
            "2026-11-30 12:34:56+02:00:00",
            // Date
            "2026-11-30",
            "2026/11/30",
            "2026-11/30",
            "2026/11-30",
            "abc2026-11-30xyz",
            "12345-12-34",
            "2026-11-301.2.3.4",
            "2026-11-30.1.2.3.4",
            // Time
            "1:23:45",
            "12:34:56",
            "12:34:56.789",
            "12:34:56,78901234",
            "12:34:56.",
            "123:45:67",
            "12:34:567",
            "12:34:5678-11-30",
            "12:34:56789-11-30",
            "12:34:562026-11-30",
            "12:34:56.2026-11-30",
            "12:34:56.992026-11-30",
            "12:34:561.2.3.4",
            "12:34:56.1.2.3.4",
            // GUID
            "5f2b1c9e-0a41-4c3e-9d1b-7e2f6a8b9c0d",
            "5F2B1C9E-0A41-4C3E-9D1B-7E2F6A8B9C0D",
            "012345678-1234-5678-90ab-cdef12345678",
            "a12345678-1234-5678-90ab-cdef12345678",
            "deadbeef12345678-1234-5678-90ab-cdef12345678",
            "12345678-1234-5678-90ab-cdef2026-11-30",
            "12345678-1234-5678-90ab-cdef1234567890-11-30",
            "12345678-1234-5678-90ab-cdef12345612:34:56",
            "12345678-1234-5678-90ab-cdef123456789:12:34",
            "5f2b1c9g-0a41-4c3e-9d1b-7e2f6a8b9c0d",
            // IPv4
            "0.0.0.0",
            "10.0.0.12",
            "192.168.1.255",
            "1.2.3.4.5",
            "1.2.3",
            ".1.2.3.4",
            "1.2.3.4.",
            "1234.2.3.4",
            "1.2.3.4567",
            "1.2.3.42026-11-30",
            "1.2.3.1234-56-78",
            "1.2.3.12:34:56",
            "1.2.3.456:12:34",
            "1.2.3.4.2026-11-30",
            "1.2.3.4abcdef1-1234-5678-90ab-cdef12345678",
            "1.2.3.4abcdef12-1234-5678-90ab-cdef12345678",
            "deadbeef1.2.3.4",
            "abcdef123.4.5.6",
            // IPv6
            "fe80:0000:0000:0000:0202:b3ff:fe1e:8329",
            "1:2:3",
            "a:b:c",
            "1:2:3:4:5:6:7:8:9",
            "1:2",
            "::1",
            "fe80:12:34:56",
            "fe80:ab12:34:56",
            "a:b:c:12:34:56",
            "a:b:c:d12:34:56",
            "a:b:c:1.2.3.4",
            "a:b:c:d1.2.3.4",
            "a:b:c:d1234-56-78",
            "fe80:0000:00:00:0202",
            "0xab:cd:ef",
            "1.2:3:4",
            "12345ab:cd:ef",
            // Hex
            "0x0",
            "0XDEADBEEF",
            "foo0x1234",
            "0x1234zz",
            "00x1234",
            "0x2026-11-30",
            "0x12026-11-30",
            "0x1.2.3.4",
            "0xa1.2.3.4",
            "0x1234567890:12:34",
            "0x12345678-1234-5678-90ab-cdef12345678",
            "deadbeef",
            "deadbee",
            "deadbeef0",
            "deadbeefg",
            "gdeadbeef",
            "123deadbeef",
            "deadbeef0x1234",
            "12345678",
            "1234567",
            "12345678.90",
            "12.34567890",
            "12.34567890a",
            "12.34567890g",
            "12345678:12:34:56",
            "1234567890:12:34",
            "dead2026-11-30",
            // Numbers & boundaries
            "0",
            "42",
            "3.14",
            "12.34:56:78",
            "12.345:67:89",
            "1.0x1234",
            "1.20x1234",
            "1234567.2026-11-30",
            "1.234567890-11-30",
            "12.3456789012-11-30",
            "12.345678901234-11-30",
            // Placeholders & XML
            "<ts>",
            "<TS>",
            "<guid>",
            "<ip>",
            "<hex>",
            "<num>",
            "<<ts>",
            "<ts>foo<num>bar",
            "<TraceEvent Time=\"2026-11-30T08:12:33.456+01:00\" Tid=\"4096\" Level=\"Error\" Code=\"0x80070005\" Session=\"5f2b1c9e-0a41-4c3e-9d1b-7e2f6a8b9c0d\">Printer tray 2 IP 192.168.10.42 failed after 15.25ms</TraceEvent>",
            longGenTrace,
            // Unicode (BMP letters, LetterNumber Ⅳ, OtherNumber ²½, supplementary surrogate pair)
            "Fehler beim Öffnen \"C:\\Temp\" (0x80070005) ÄÖÜß ΣΩΨ",
            "Chapter Ⅳ: 10² + ½ = 100.5",
            "Surrogate \uD801\uDC00 test 42",
        ];

        byte[] emptyAttrs = "{}"u8.ToArray();
        foreach (string input in cases)
        {
            string expectedMasked = MaskReference(input);
            string actualMasked = RowHashes.Mask(input);
            Assert.Equal(expectedMasked, actualMasked);

            List<string> expectedTokens = TokenReference().Matches(expectedMasked).Select(m => m.Value).ToList();
            List<string> actualTokens = RowHashes.Tokenize(actualMasked);
            Assert.Equal(expectedTokens, actualTokens);

            long expectedSim = SimHashReference(emptyAttrs, "logs/GenTrace.xml", input, "T01");
            long actualSim = RowHashes.SimHash(emptyAttrs, "logs/GenTrace.xml", input, "T01");
            Assert.Equal(expectedSim, actualSim);
        }
    }

    [Fact]
    public void Single_pass_mask_and_tokenizer_match_regex_reference_on_random_adversarial_inputs()
    {
        var rng = new Random(20261130);
        string[] fragments =
        [
            "2026-11-30", "2026/11/30", "10:00:00", "1:23:45", "T", " ", ".", ",", "-", "/", ":", "+", "Z",
            "0x", "0X", "deadbeef", "abcd", "1234", "56", "7", "890", "0", "1", "a", "f",
            "1.2.3.4", "fe80:1:2", "a:b:c", "5f2b1c9e-0a41-4c3e-9d1b-7e2f6a8b9c0d",
            "<ts>", "<num>", "<tag>", "g", "x", "X", "Ü", "²", "Ⅳ",
        ];

        for (int iter = 0; iter < 5000; iter++)
        {
            int parts = rng.Next(1, 9);
            var sb = new StringBuilder(64);
            for (int p = 0; p < parts; p++)
            {
                sb.Append(fragments[rng.Next(fragments.Length)]);
            }
            string s = sb.ToString();
            string expectedMasked = MaskReference(s);
            string actualMasked = RowHashes.Mask(s);
            Assert.True(expectedMasked == actualMasked, $"Input: {s}\nExpected: {expectedMasked}\nActual:   {actualMasked}");

            List<string> expectedTokens = TokenReference().Matches(expectedMasked).Select(m => m.Value).ToList();
            List<string> actualTokens = RowHashes.Tokenize(actualMasked);
            Assert.Equal(expectedTokens, actualTokens);
        }
    }

    private static string MaskReference(string text)
    {
        string s = DateTimeRef().Replace(text, "<ts>");
        s = DateRef().Replace(s, "<ts>");
        s = TimeRef().Replace(s, "<ts>");
        s = GuidRef().Replace(s, "<guid>");
        s = IPv4Ref().Replace(s, "<ip>");
        s = IPv6Ref().Replace(s, "<ip>");
        s = HexRef().Replace(s, "<hex>");
        s = NumberRef().Replace(s, "<num>");
        return s.ToLowerInvariant();
    }

    private static long SimHashReference(ReadOnlySpan<byte> attrsJson, string file, string raw, string terminal)
    {
        long[] counters = new long[64];
        bool any = false;
        void Add(string feature, int weight)
        {
            any = true;
            ulong h = XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(feature));
            for (int i = 0; i < 64; i++)
            {
                counters[i] += ((h >> i) & 1) == 1 ? weight : -weight;
            }
        }

        string? previous = null;
        foreach (Match m in TokenReference().Matches(MaskReference(raw)))
        {
            Add("w:" + m.Value, 1);
            if (previous is not null)
            {
                Add("b:" + previous + " " + m.Value, 1);
            }
            previous = m.Value;
        }
        using (JsonDocument attrs = JsonDocument.Parse(attrsJson.ToArray()))
        {
            foreach (JsonProperty p in attrs.RootElement.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                IEnumerable<JsonElement> values = p.Value.ValueKind == JsonValueKind.Array ? p.Value.EnumerateArray() : [p.Value];
                foreach (JsonElement v in values)
                {
                    string text = v.ValueKind == JsonValueKind.String ? v.GetString()! : v.ValueKind == JsonValueKind.Null ? "" : v.GetRawText();
                    Add("a:" + p.Name + "=" + MaskReference(text), 2);
                }
            }
        }
        if (terminal.Length > 0)
        {
            Add("t:" + terminal.ToLowerInvariant(), 2);
        }
        int slash = Math.Max(file.LastIndexOf('/'), file.LastIndexOf('\\'));
        string name = slash < 0 ? file : file[(slash + 1)..];
        if (name.Length > 0)
        {
            Add("f:" + name.ToLowerInvariant(), 1);
        }
        if (!any) return 0;
        ulong result = 0;
        for (int i = 0; i < 64; i++)
        {
            if (counters[i] > 0) result |= 1UL << i;
        }
        return unchecked((long)result);
    }

    [GeneratedRegex(@"[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?(?:Z|[+-][0-9]{2}:?[0-9]{2})?", RegexOptions.CultureInvariant)]
    private static partial Regex DateTimeRef();

    [GeneratedRegex(@"[0-9]{4}[-/][0-9]{2}[-/][0-9]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex DateRef();

    [GeneratedRegex(@"[0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex TimeRef();

    [GeneratedRegex(@"[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex GuidRef();

    [GeneratedRegex(@"(?<![0-9.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?![0-9.])", RegexOptions.CultureInvariant)]
    private static partial Regex IPv4Ref();

    [GeneratedRegex(@"(?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{1,4}:){2,7}[0-9A-Fa-f]{1,4}(?![0-9A-Fa-f:])", RegexOptions.CultureInvariant)]
    private static partial Regex IPv6Ref();

    [GeneratedRegex(@"0[xX][0-9A-Fa-f]+|(?<![0-9A-Za-z])[0-9A-Fa-f]{8,}(?![0-9A-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex HexRef();

    [GeneratedRegex(@"[0-9]+(?:\.[0-9]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex NumberRef();

    [GeneratedRegex(@"<(?:ts|guid|ip|hex|num)>|[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenReference();
}
