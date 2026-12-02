// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace Fbmcp.Pipeline.Tests;

/// <summary>The rows the bridge's records become, read back through fbmdr's json reporter.</summary>
public sealed class BridgeTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private List<JsonElement> Rows(string log, string attributes, string bridge = "", string parse = """{ "parser": "lines" }""", bool stored = true)
    {
        string zip = _fx.Zip("x.zip", ("logs/a.log", log, stored));
        var wf = _fx.Workflow(parse: parse,
            attributes: attributes,
            reporters: """[ { "type": "json", "path": "out/lines.ndjson" } ]""",
            extra: bridge.Length == 0 ? "" : $$""", "bridge": {{bridge}}""");
        RunResult r = _fx.Run(wf, [zip]);
        Assert.True(r.Status == RunStatus.Succeeded, r.Error + string.Join("; ", r.Files.Select(f => f.Error)));

        return File.ReadAllLines(Path.Combine(_fx.Root, "workflows", "out", "lines.ndjson"))
            .Select(l => JsonDocument.Parse(l).RootElement)
            .ToList();
    }

    [Fact]
    public void A_row_has_the_standard_columns_and_the_listed_attributes()
    {
        JsonElement row = Rows("2026-11-29T10:00:01Z [WARN] io db: timeout\n", """[ "level", "msg" ]""",
            parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" } }""")[0];

        Assert.Equal(new DateTimeOffset(2026, 11, 29, 10, 0, 1, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000, row.GetProperty("event_ts").GetInt64());
        Assert.Equal(1, row.GetProperty("line").GetInt32());
        Assert.EndsWith("x.zip", row.GetProperty("archive").GetString(), StringComparison.Ordinal);
        Assert.Equal("logs/a.log", row.GetProperty("file").GetString());
        Assert.Equal("", row.GetProperty("inner_archive").GetString());
        Assert.Equal("WARN", row.GetProperty("level").GetString());
        Assert.Equal("timeout", row.GetProperty("msg").GetString());
        Assert.False(row.TryGetProperty("thread", out _)); // Parsed, but not listed.
        Assert.Equal("2026-11-29T10:00:01Z [WARN] io db: timeout", row.GetProperty("raw").GetString());
        Assert.Equal("2026-11-29", row.GetProperty("event_date").GetString());
        Assert.Equal("10:00:01.000", row.GetProperty("event_time").GetString());
        Assert.Equal("", row.GetProperty("terminal").GetString());
        Assert.Equal("wf", row.GetProperty("workflow").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("workflow_revision").ValueKind);
        Assert.Equal(64, row.GetProperty("config_hash").GetString()!.Length);
        Assert.Equal(26, row.GetProperty("run_id").GetString()!.Length);
        foreach (string key in new[] { "instance", "cycle_id", "backup_dir" })
        {
            Assert.Equal(JsonValueKind.String, row.GetProperty(key).ValueKind);
        }
    }

    [Fact]
    public void A_record_without_a_time_has_no_event_time()
    {
        JsonElement row = Rows("no time here\n", "[]")[0];
        Assert.Equal(JsonValueKind.Null, row.GetProperty("event_ts").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("event_date").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("event_time").ValueKind);
    }

    [Fact]
    public void Raw_is_always_written() =>
        Assert.Equal("hello \"world\"", Rows("hello \"world\"\n", "[]")[0].GetProperty("raw").GetString());

    [Theory]
    [InlineData("first", "1")]
    [InlineData("last", "2")]
    [InlineData("array", "[\"1\",\"2\"]")]
    public void Repeated_attribute_keys_follow_the_bridge_setting(string mode, string expected)
    {
        JsonElement row = Rows("k=1 k=2 other=x\n", """[ "k", "other" ]""", $$"""{ "duplicateAttributes": "{{mode}}" }""", parse: """{ "parser": "logfmt" }""")[0];

        Assert.Equal(expected, row.GetProperty("k").GetString());
        Assert.Equal("x", row.GetProperty("other").GetString());
    }

    [Fact]
    public void Text_that_is_not_utf8_is_replaced_instead_of_failing()
    {
        string zip = _fx.ZipBytes("bad.zip", ("logs/a.log", [(byte)'o', (byte)'k', 0xFF, 0xFE, (byte)'\n'], true));
        var wf = _fx.Workflow(parse: """{ "parser": "lines", "options": { "encoding": "utf8" } }""",
            attributes: """[ "msg" ]""");

        RunResult r = _fx.Run(wf, [zip]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.StartsWith("ok�", _fx.CsvTable()[0]["msg"], StringComparison.Ordinal);
    }
}
