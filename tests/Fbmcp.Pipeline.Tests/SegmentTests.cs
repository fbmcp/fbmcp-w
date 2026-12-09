// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Native;
using Fbmcp.Pipeline.Segments;

namespace Fbmcp.Pipeline.Tests;

/// <summary>Rows for fbmcp-c leave as segments (fbmcp-c docs/segment-format.md), not through fbmdr's JSON.</summary>
public sealed class SegmentTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    [Fact]
    public void An_ingest_rows_reporter_is_routed_to_segments_and_others_stay()
    {
        string config = """
            {"reporters":[{"type":"http","url":"http://127.0.0.1:5080/ingest/rows","auth":{"type":"bearer","token":"${env:SEG_TEST_TOKEN}"}},
                          {"type":"csv","path":"out.csv"}]}
            """;
        Environment.SetEnvironmentVariable("SEG_TEST_TOKEN", "t0k");
        (SegmentTarget? target, string? others) = SegmentRoute.Split(config);
        Assert.Equal("http://127.0.0.1:5080/ingest/segments", target!.Url.ToString());
        Assert.Equal("t0k", target.Token);
        Assert.Equal("csv", (string?)JsonNode.Parse(others!)!["reporters"]![0]!["type"]);
        Assert.Null(SegmentRoute.Split("""{"reporters":[{"type":"http","url":"http://x/ingest/rows"}]}""").Others);
        Assert.Null(SegmentRoute.Split("""{"reporters":[{"type":"csv","path":"a.csv"}]}""").Target);
    }

    [Fact]
    public void A_run_sends_every_matched_row_as_segments()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));

        string zip = _fx.Zip("seg.zip", ("logs/a.log", Fixture.LogLines(2500), false), ("logs/b.log", Fixture.LogLines(30, hour: 11), true));
        RunResult r = _fx.Run(_fx.Workflow(
            parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""",
            reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]"""), [zip]);
        listener.Stop();

        Assert.Equal(RunStatus.Succeeded, r.Status);
        long expected = r.Files.Sum(f => (long)f.RecordsMatched);
        Assert.Equal(834 + 10, expected);
        Assert.Equal((ulong)expected, r.Report!.RowsOut);

        long rows = 0, segments = 0;
        var requests = new HashSet<long>();
        lock (bodies)
        {
            foreach (byte[] body in bodies)
            {
                Assert.Equal("FBS1"u8.ToArray(), body[..4]);
                Assert.Equal(SegmentSender.Crc32C(body.AsSpan(0, body.Length - 4)), BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(body.Length - 4)));
                int at = 4;
                int headerLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                JsonObject header = JsonNode.Parse(body.AsSpan(at + 4, headerLen))!.AsObject();
                Assert.True(requests.Add((long)header["request"]!), "a request number is never reused");
                Assert.Equal(r.RunId, (string?)header["run_id"]);
                at += 4 + headerLen;
                int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                at += 4;
                for (int s = 0; s < count; s++)
                {
                    int metaLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    at += 4 + metaLen;
                    int rawLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    int dataLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 4));
                    byte[] columns = new byte[rawLen];
                    Zstd.Decompress(body.AsSpan(at + 8, dataLen), columns);
                    at += 8 + dataLen;
                    // The columns start with the row count (a varint), at most 1,000.
                    int n = columns[0] < 0x80 ? columns[0] : (columns[0] & 0x7F) | (columns[1] << 7);
                    Assert.InRange(n, 1, SegmentEncoder.MaxRows);
                    rows += n;
                    segments++;
                }
                Assert.Equal(body.Length - 4, at);
            }
        }
        Assert.Equal(expected, rows);
        Assert.True(segments >= 2, "a segment never spans two files");
    }

    [Fact]
    public void Rule_step_lines_are_not_sent_as_segment_rows()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));

        // The main filter keeps ERROR lines; the rule's step keeps WARN lines too, for the rule only.
        string zip = _fx.Zip("rules.zip", ("logs/a.log", Fixture.LogLines(600), false));
        RunResult r = _fx.Run(_fx.Workflow(
            parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""",
            reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]""",
            extra: """
                , "schemaVersion": 3,
                "rules": { "entries": [ { "name": "warns", "kind": "duration", "rows": false,
                  "steps": [ { "filter": { "attribute": "level", "equals": "WARN" } }, { "filter": { "contains": "never there" } } ] } ] }
                """), [zip]);
        listener.Stop();

        Assert.Equal(RunStatus.Succeeded, r.Status);
        Assert.Equal(200UL, r.Files.Single().RecordsMatched);
        Assert.Equal(200UL, r.Report!.RowsOut);
        Assert.Equal(80, r.Rules!.Rules.Single().Hits); // i % 5 == 0 and not i % 3 == 0.
        long rows = 0;
        lock (bodies)
        {
            foreach (byte[] body in bodies)
            {
                int at = 4;
                at += 4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                at += 4;
                for (int s = 0; s < count; s++)
                {
                    at += 4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    int rawLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    int dataLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 4));
                    byte[] columns = new byte[rawLen];
                    Zstd.Decompress(body.AsSpan(at + 8, dataLen), columns);
                    at += 8 + dataLen;
                    rows += columns[0] < 0x80 ? columns[0] : (columns[0] & 0x7F) | (columns[1] << 7);
                }
            }
        }
        Assert.Equal(200, rows);
    }

    [Fact]
    public void A_category_value_is_a_row_attribute_in_the_segment()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));

        string zip = _fx.Zip("cat.zip", ("logs/a.log", Fixture.LogLines(12), false));
        RunResult r = _fx.Run(_fx.Workflow(
            reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]""",
            extra: """
                , "categories": { "entries": [ { "name": "severity", "attr": "level" } ] }
                """), [zip]);
        listener.Stop();

        Assert.Equal(RunStatus.Succeeded, r.Status);
        Assert.Equal(12L, r.Categories.Aggregate(0L, (sum, c) => sum + c.Matched));
        bool sawName = false, sawValue = false;
        lock (bodies)
        {
            foreach (byte[] body in bodies)
            {
                int at = 4;
                int headerLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                at += 4 + headerLen;
                int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                at += 4;
                for (int s = 0; s < count; s++)
                {
                    int metaLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    ReadOnlySpan<byte> meta = body.AsSpan(at + 4, metaLen);
                    at += 4 + metaLen;
                    int rawLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    int dataLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 4));
                    at += 8 + dataLen;
                    // The category is a column in the metadata, with its value set (the skip index).
                    sawName |= meta.IndexOf("severity"u8) >= 0;
                    sawValue |= meta.IndexOf("ERROR"u8) >= 0;
                }
            }
        }
        Assert.True(sawName, "the category is a row attribute in the segment");
        Assert.True(sawValue, "the derived value is in the attribute's value set");
    }

    [Fact]
    public void Rule_rows_are_sent_as_rule_segments_with_their_statistics()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));

        static string Line(string time, string msg, string txn, string level = "INFO") =>
            "{\"time\":\"2026-11-29T" + time + "Z\",\"level\":\"" + level + "\",\"msg\":\"" + msg + "\",\"txn\":\"" + txn + "\"}\n";
        string log = Line("10:00:00", "PAY START", "7") + Line("10:00:01", "PAY START", "8")
            + Line("10:00:03", "jam", "8", "ERROR") + Line("10:00:04", "PAY END", "8") + Line("10:00:05", "PAY END", "7");
        string zip = _fx.Zip("pay.zip", ("logs/app.log", log, false));
        RunResult r = _fx.Run(_fx.Workflow(
            parse: """{ "parser": "jsonl", "filter": { "attribute": "level", "equals": "ERROR" } }""",
            reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]""",
            extra: """
                , "schemaVersion": 3,
                "rules": { "entries": [ { "name": "pay", "kind": "sequence", "by": [ "attrs.txn" ],
                  "steps": [ { "name": "start", "filter": { "contains": "PAY START" } },
                             { "name": "error", "filter": { "attribute": "level", "equals": "ERROR" }, "mode": "forbidden" },
                             { "name": "end", "filter": { "contains": "PAY END" } } ] } ] }
                """), [zip]);
        listener.Stop();

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal(2UL, r.Rules!.Segments!.RowsWritten);
        Assert.Equal(1UL, r.Report!.RowsOut); // The match rows are the ERROR line only.

        var outcomes = new List<string>();
        long durations = 0, durationSum = 0, rows = 0;
        lock (bodies)
        {
            foreach (byte[] body in bodies)
            {
                int at = 4;
                int headerLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                JsonObject header = JsonNode.Parse(body.AsSpan(at + 4, headerLen))!.AsObject();
                at += 4 + headerLen;
                int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                at += 4;
                for (int s = 0; s < count; s++)
                {
                    int metaLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    byte[] meta = body.AsSpan(at + 4, metaLen).ToArray();
                    at += 4 + metaLen;
                    at += 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 4));
                    if ((string?)header["rule"] != "pay") continue;
                    var m = new MetaReader(meta);
                    for (int k = 0; k < 4; k++) m.Str(); // terminal, archive, inner archive, file
                    long n = m.Var();
                    rows += n;
                    Assert.Equal(n, m.Var()); // every rule row has a time
                    m.Zig();
                    m.Zig();
                    long attrs = m.Var();
                    var names = new List<string>();
                    for (long a = 0; a < attrs; a++)
                    {
                        names.Add(m.Str());
                        if (m.Byte() == 0) continue;
                        long values = m.Var();
                        for (long v = 0; v < values; v++)
                        {
                            if (m.Byte() == 1) m.Str();
                        }
                    }
                    Assert.Equal(["outcome", "failed_step", "end_ts", "duration_ms", "start_ms", "start_file", "start_line", "start_raw",
                                  "error_ms", "error_file", "error_line", "error_raw", "end_ms", "end_file", "end_line", "end_raw"], names);
                    for (long minutes = m.Var(), i = 0; i < minutes; i++)
                    {
                        m.Zig();
                        m.Var();
                    }
                    for (long numbers = m.Var(), i = 0; i < numbers; i++)
                    {
                        m.Var(); m.Zig(); m.Var(); m.Skip(24); m.Zig(); m.Var(); m.Skip(8); m.Zig(); m.Var(); m.Skip(8);
                    }
                    for (long stats = m.Var(), i = 0; i < stats; i++)
                    {
                        m.Zig();
                        outcomes.Add(m.Str());
                        m.Var();
                        long durN = m.Var();
                        durations += durN;
                        durationSum += m.Zig();
                        m.Zig();
                        m.Zig();
                        long inSketch = 0;
                        for (long buckets = m.Var(), b = 0; b < buckets; b++)
                        {
                            m.Zig();
                            inSketch += m.Var();
                        }
                        Assert.Equal(durN, inSketch);
                    }
                    Assert.True(m.AtEnd, "the rule section ends the metadata");
                }
            }
        }
        Assert.Equal(2, rows);
        Assert.Equal(["completed", "failed"], outcomes.Order(StringComparer.Ordinal));
        Assert.Equal((2L, 5000L + 3000L), (durations, durationSum));
    }

    /// <summary>Reads segment metadata: varints, zig-zag varints, strings (a varint length, then UTF-8).</summary>
    private sealed class MetaReader(byte[] data)
    {
        private int _at;

        public bool AtEnd => _at == data.Length;

        public byte Byte() => data[_at++];

        public long Var()
        {
            ulong v = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = data[_at++];
                v |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80) return (long)v;
            }
        }

        public long Zig()
        {
            ulong v = (ulong)Var();
            return (long)(v >> 1) ^ -(long)(v & 1);
        }

        public string Str()
        {
            int n = (int)Var();
            string s = Encoding.UTF8.GetString(data, _at, n);
            _at += n;
            return s;
        }

        public void Skip(int n) => _at += n;
    }

    /// <summary>A minimal HTTP/1.1 server: reads each request body, answers 204.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_snapshot_run_commits_or_aborts(bool cancel)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));

        string zip = _fx.Zip("snap.zip", ("logs/a.log", Fixture.LogLines(300), false));
        using var cts = new CancellationTokenSource();
        if (cancel) cts.Cancel();
        RunResult r = _fx.Run(_fx.Workflow(
            parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""",
            reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]""",
            extra: """, "schemaVersion": 4, "dataset": { "mode": "snapshot" }"""), [zip], ct: cts.Token);
        listener.Stop();

        JsonObject[] ends;
        lock (bodies)
        {
            ends = [.. bodies.Where(b => b.Length > 0 && b[0] == (byte)'{').Select(b => JsonNode.Parse(b)!.AsObject())];
        }
        JsonObject end = Assert.Single(ends);
        Assert.Equal(r.RunId, (string?)end["run_id"]);
        Assert.Equal("wf", (string?)end["workflow"]);
        if (cancel)
        {
            Assert.Equal(RunStatus.Cancelled, r.Status);
            Assert.Equal("abort", (string?)end["outcome"]);
            Assert.Null(end["rows"]);
        }
        else
        {
            Assert.Equal(RunStatus.Succeeded, r.Status);
            Assert.Equal("commit", (string?)end["outcome"]);
            Assert.Equal((long)r.Report!.RowsOut, (long)end["rows"]!);
        }
    }

    [Fact]
    public void A_run_sends_dataset_measures_before_the_snapshot_commit()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));

        string zip = _fx.Zip("measures.zip", ("logs/a.log", Fixture.LogLines(300), false));
        RunResult r = _fx.Run(_fx.Workflow(
            parse: """{ "parser": "pattern", "settings": { "pattern": "%{ts:iso8601} [%{level}] %{thread} %{logger}: message %{n}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""",
            reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]""",
            attributes: """[ "level", "thread", "n" ]""",
            extra: """, "schemaVersion": 4, "dataset": { "shape": "measurements", "mode": "snapshot", "fields": { "thread": "dimension", "n": "measure" } }"""), [zip]);
        listener.Stop();

        Assert.Equal(RunStatus.Succeeded, r.Status);
        JsonObject[] json;
        lock (bodies)
        {
            json = [.. bodies.Where(b => b.Length > 0 && b[0] == (byte)'{').Select(b => JsonNode.Parse(b)!.AsObject())];
        }
        // The measures first, the commit last.
        Assert.Equal("commit", (string?)json[^1]["outcome"]);
        JsonObject[] rows = [.. json[..^1].SelectMany(b => b["rows"]!.AsArray().Select(x => x!.AsObject()))];
        Assert.All(json[..^1], b => Assert.NotNull(b["request"]));
        // Every third line is an ERROR: n = 0, 3, … 297.
        JsonObject all = Assert.Single(rows, x => (string?)x["dimension"] == "" && (string?)x["measure"] == "n");
        Assert.Equal("2026-11-29", (string?)all["day"]);
        Assert.Equal(100, (long)all["n"]!);
        Assert.Equal(14850, (double)all["sum"]!);
        Assert.Equal(297, (double)all["max"]!);
        Assert.Equal(4, rows.Count(x => (string?)x["dimension"] == "thread" && (string?)x["measure"] == ""));
        Assert.Equal(100, rows.Where(x => (string?)x["dimension"] == "@source" && (string?)x["measure"] == "").Sum(x => (long)x["n"]!));
        Assert.Contains(r.Report!.Reporters, x => x.Name == "fbmcp-c measures" && x.RowsWritten == (ulong)rows.Length);
    }

    [Fact]
    public void A_snapshot_run_that_reads_no_file_aborts()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));

        string zip = _fx.Zip("none.zip", ("logs/a.txt", Fixture.LogLines(10), false));
        RunResult r = _fx.Run(_fx.Workflow(
            reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]""",
            extra: """, "schemaVersion": 4, "dataset": { "mode": "snapshot" }"""), [zip]);
        listener.Stop();

        Assert.Empty(r.Files);
        JsonObject end;
        lock (bodies)
        {
            end = JsonNode.Parse(Assert.Single(bodies, b => b.Length > 0 && b[0] == (byte)'{'))!.AsObject();
        }
        Assert.Equal("abort", (string?)end["outcome"]);
    }

    [Fact]
    public void The_snapshot_commit_goes_next_to_the_rows_reporter()
    {
        SegmentTarget t = SegmentRoute.Snapshot("""{"reporters":[{"type":"csv","path":"x.csv"},{"type":"http","url":"https://c.example/api/ingest/rows","auth":{"type":"bearer","token":"t1"}}]}""")!;
        Assert.Equal("https://c.example/api/ingest/snapshots", t.Url.ToString());
        Assert.Equal("t1", t.Token);
        Assert.Null(SegmentRoute.Snapshot("""{"reporters":[{"type":"csv","path":"x.csv"}]}"""));
    }

    [Fact]
    public void The_run_report_goes_next_to_the_rows_reporter_and_needs_a_token()
    {
        SegmentTarget t = SegmentRoute.Runs("""{"reporters":[{"type":"http","url":"https://c.example/api/ingest/rows","auth":{"type":"bearer","token":"t1"}}]}""")!;
        Assert.Equal("https://c.example/api/ingest/runs", t.Url.ToString());
        Assert.Equal("t1", t.Token);
        Assert.Null(SegmentRoute.Runs("""{"reporters":[{"type":"http","url":"https://c.example/api/ingest/rows"}]}"""));
        Assert.Null(SegmentRoute.Runs("""{"reporters":[{"type":"csv","path":"x.csv"}]}"""));
    }

    [Fact]
    public void The_run_report_body_has_the_contract_fields()
    {
        var run = new RowContext { RunId = "01R", Instance = "agent-1", Workflow = "wf" };
        var result = new RunResult
        {
            Status = RunStatus.Failed,
            StartedAt = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(2)),
            FinishedAt = new DateTimeOffset(2026, 12, 1, 8, 0, 5, TimeSpan.FromHours(2)),
            Error = "snapshot commit rejected (400)",
            Stats = new RunStats { Files = 2, FilesFailed = 1, Records = 9, Bytes = 10, Rows = 7, Rejected = 1, DurationMs = 5000, RowsPerSec = 1.4 },
        };
        JsonObject b = JsonNode.Parse(RunReport.Body(run, result))!.AsObject();
        Assert.Equal("01R", (string?)b["run_id"]);
        Assert.Equal("agent-1", (string?)b["instance"]);
        Assert.Equal("wf", (string?)b["workflow"]);
        Assert.Equal("failed", (string?)b["status"]);
        Assert.Equal("2026-12-01T06:00:00.000Z", (string?)b["started_at"]);
        Assert.Equal("2026-12-01T06:00:05.000Z", (string?)b["finished_at"]);
        Assert.Equal("snapshot commit rejected (400)", (string?)b["error"]);
        Assert.Equal(1, (int)b["stats"]!["filesFailed"]!);
        Assert.Equal(7, (long)b["stats"]!["rows"]!);
        Assert.Equal(5000, (long)b["stats"]!["durationMs"]!);
        Assert.Equal(1.4, (double)b["stats"]!["rowsPerSec"]!);
        Assert.Equal("succeeded", (string?)JsonNode.Parse(RunReport.Body(run, result with { Status = RunStatus.PartiallySucceeded, Error = null }))!["status"]);
    }

    [Fact]
    public void A_run_reports_its_result_once_when_asked_to_and_only_with_a_token()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));
        string zip = _fx.Zip("rep.zip", ("logs/a.txt", Fixture.LogLines(10), false));

        string withToken = $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows", "auth": { "type": "bearer", "token": "t" } } ]""";
        RunResult asWork = _fx.Run(_fx.Workflow(reporters: withToken), [zip]);
        RunResult noToken = _fx.Run(_fx.Workflow(reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]"""), [zip], reportRun: true);
        Assert.DoesNotContain(Reports(bodies), _ => true);

        var observer = new CollectingObserver();
        RunResult r = _fx.Run(_fx.Workflow(reporters: withToken), [zip], observer, reportRun: true);
        listener.Stop();

        JsonObject report = Assert.Single(Reports(bodies));
        Assert.Equal(r.RunId, (string?)report["run_id"]);
        Assert.Equal("succeeded", (string?)report["status"]);
        Assert.Equal((long)r.Stats!.Rows, (long)report["stats"]!["rows"]!);
        Assert.Null((string?)Assert.Single(observer.Events, e => e.Type == RunEventTypes.RunReported).Data["error"]);
        Assert.NotEqual(RunStatus.Failed, asWork.Status);
        Assert.NotEqual(RunStatus.Failed, noToken.Status);
    }

    [Fact]
    public void A_run_report_that_cannot_be_sent_returns_why_instead_of_throwing()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // Nothing listens: every attempt is refused.
        string? failure = RunReport.Send(new SegmentTarget(new Uri($"http://127.0.0.1:{port}/ingest/runs"), "t"), new RowContext(), new RunResult());
        Assert.Contains("run report", failure);
    }

    private static List<JsonObject> Reports(List<byte[]> bodies)
    {
        lock (bodies)
        {
            return [.. bodies.Where(b => b.Length > 0 && b[0] == (byte)'{').Select(b => JsonNode.Parse(b)!.AsObject()).Where(o => o["stats"] is not null)];
        }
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
                        int prev3 = 0;
                        while (true)
                        {
                            int b = stream.ReadByte();
                            if (b < 0) return;
                            head.Append((char)b);
                            prev3 = (prev3 << 8 | b) & 0x7FFFFFFF;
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
