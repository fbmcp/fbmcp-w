// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace Fbmcp.Pipeline.Tests;

/// <summary>The NDJSON lines the bridge sends to fbmdr, read back through fbmdr's json reporter.</summary>
public sealed class BridgeTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private List<JsonElement> Lines(string log, string bridge = "", string parse = """{ "parser": "lines" }""", bool stored = true)
    {
        string zip = _fx.Zip("x.zip", ("logs/a.log", log, stored));
        var wf = _fx.Workflow(parse: parse,
            fields: """[ { "name": "all", "path": "$", "type": "json" } ]""",
            reporters: """[ { "type": "json", "path": "out/lines.ndjson" } ]""",
            extra: bridge.Length == 0 ? "" : $$""", "bridge": {{bridge}}""");
        RunResult r = _fx.Run(wf, [zip]);
        Assert.True(r.Status == RunStatus.Succeeded, r.Error + string.Join("; ", r.Files.Select(f => f.Error)));

        return File.ReadAllLines(Path.Combine(_fx.Root, "workflows", "out", "lines.ndjson"))
            .Select(l => JsonDocument.Parse(JsonDocument.Parse(l).RootElement.GetProperty("all").GetRawText()).RootElement)
            .ToList();
    }

    [Fact]
    public void A_record_has_the_documented_shape()
    {
        JsonElement line = Lines("2026-11-29T10:00:01Z [WARN] io db: timeout\n",
            parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" } }""")[0];

        Assert.Equal(new DateTimeOffset(2026, 11, 29, 10, 0, 1, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000, line.GetProperty("ts").GetInt64());
        Assert.True(line.GetProperty("has_time").GetBoolean());
        Assert.Equal(1, line.GetProperty("line").GetInt32());
        Assert.Equal(0, line.GetProperty("offset").GetInt32());
        Assert.EndsWith("x.zip", line.GetProperty("source").GetProperty("archive").GetString(), StringComparison.Ordinal);
        Assert.Equal("logs/a.log", line.GetProperty("source").GetProperty("path").GetString());
        Assert.Equal("", line.GetProperty("source").GetProperty("inner").GetString()); // Always written: inner_archive is a column.
        Assert.Equal("WARN", line.GetProperty("attrs").GetProperty("level").GetString());
        Assert.Equal("timeout", line.GetProperty("attrs").GetProperty("msg").GetString());
        Assert.Equal("2026-11-29T10:00:01Z [WARN] io db: timeout", line.GetProperty("raw").GetString());
        Assert.Equal("2026-11-29", line.GetProperty("date").GetString());
        Assert.Equal("10:00:01.000", line.GetProperty("time").GetString());
        Assert.Equal("", line.GetProperty("source").GetProperty("terminal").GetString());
        Assert.Equal(line.GetProperty("attrs").GetRawText(), line.GetProperty("attrs_json").GetString());
        Assert.Equal(64, line.GetProperty("hash").GetProperty("row").GetString()!.Length);
        Assert.Equal(JsonValueKind.Number, line.GetProperty("hash").GetProperty("sim").ValueKind);
        Assert.Equal(1, line.GetProperty("hash").GetProperty("version").GetInt32());

        JsonElement run = line.GetProperty("run");
        Assert.Equal("wf", run.GetProperty("workflow").GetString());
        Assert.Equal(JsonValueKind.Null, run.GetProperty("revision").ValueKind);
        Assert.Equal(64, run.GetProperty("config_hash").GetString()!.Length);
        Assert.Equal(26, run.GetProperty("id").GetString()!.Length);
        foreach (string key in new[] { "instance", "cycle_id", "backup_dir" })
        {
            Assert.Equal(JsonValueKind.String, run.GetProperty(key).ValueKind);
        }
    }

    [Fact]
    public void A_record_without_a_time_has_a_null_ts()
    {
        JsonElement line = Lines("no time here\n")[0];
        Assert.Equal(JsonValueKind.Null, line.GetProperty("ts").ValueKind);
        Assert.False(line.GetProperty("has_time").GetBoolean());
        Assert.Equal(JsonValueKind.Null, line.GetProperty("date").ValueKind);
        Assert.Equal(JsonValueKind.Null, line.GetProperty("time").ValueKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{ "includeRaw": true }""")]
    [InlineData("""{ "includeRaw": false }""")]
    public void Raw_is_always_written_whatever_include_raw_says(string bridge) =>
        Assert.Equal("hello \"world\"", Lines("hello \"world\"\n", bridge)[0].GetProperty("raw").GetString());

    [Theory]
    [InlineData("first", "\"1\"")]
    [InlineData("last", "\"2\"")]
    [InlineData("array", "[\"1\",\"2\"]")]
    public void Repeated_attribute_keys_follow_the_bridge_setting(string mode, string expected)
    {
        JsonElement line = Lines("k=1 k=2 other=x\n", $$"""{ "duplicateAttributes": "{{mode}}" }""", parse: """{ "parser": "logfmt" }""")[0];

        Assert.Equal(expected, line.GetProperty("attrs").GetProperty("k").GetRawText());
        Assert.Equal("x", line.GetProperty("attrs").GetProperty("other").GetString());
    }

    [Fact]
    public void Text_that_is_not_utf8_is_replaced_instead_of_failing()
    {
        string zip = _fx.ZipBytes("bad.zip", ("logs/a.log", [(byte)'o', (byte)'k', 0xFF, 0xFE, (byte)'\n'], true));
        var wf = _fx.Workflow(parse: """{ "parser": "lines", "options": { "encoding": "utf8" } }""",
            fields: """[ { "name": "msg", "path": "$.attrs.msg" } ]""");

        RunResult r = _fx.Run(wf, [zip]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.StartsWith("ok�", _fx.CsvRows()[0], StringComparison.Ordinal);
    }
}
