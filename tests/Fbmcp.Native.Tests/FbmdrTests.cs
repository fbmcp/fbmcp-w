// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmdr;

namespace Fbmcp.Native.Tests;

public class FbmdrTests
{
    public FbmdrTests() => NativeLibraries.Initialize();

    [Fact]
    public void Reports_ndjson_records_to_csv()
    {
        using TempDir dir = TestPaths.NewTempDir();
        string csv = Path.Combine(dir.Path, "out.csv");
        string config = $$"""
            {
              "runtime": { "threads": 2 },
              "input": {
                "format": "ndjson",
                "fields": [
                  { "name": "ts",    "type": "timestamp", "format": "epoch_ns" },
                  { "name": "level", "path": "$.attrs.level" },
                  { "name": "msg",   "path": "$.attrs.msg" }
                ]
              },
              "reporters": [ { "type": "csv", "path": {{System.Text.Json.JsonSerializer.Serialize(csv)}} } ]
            }
            """;
        byte[] input = System.Text.Encoding.UTF8.GetBytes(
            """
            {"ts":1795946401000000000,"attrs":{"level":"WARN","msg":"timeout after 5s"}}
            {"ts":1795946402000000000,"attrs":{"level":"ERROR","msg":"connection timeout"}}

            """);

        using FbmdrContext ctx = FbmdrContext.FromConfig(config);
        ReportStats stats = ctx.ReportBuffer(input);

        Assert.Equal(2UL, stats.RowsOut);
        Assert.Equal(0UL, stats.RowsRejected);
        string[] lines = File.ReadAllLines(csv);
        Assert.Equal("ts,level,msg", lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.EndsWith(",WARN,timeout after 5s", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void A_bad_config_is_an_error_with_a_message()
    {
        var ex = Assert.Throws<FbmdrException>(() => FbmdrContext.FromConfig("""{ "reporters": [ { "type": "no-such" } ] }"""));
        Assert.NotEmpty(ex.Message);
    }

    [Fact]
    public void Built_in_reporters_are_registered()
    {
        using FbmdrContext ctx = FbmdrContext.FromConfig("""{ "input": { "fields": [ { "name": "a" } ] }, "reporters": [ { "type": "null" } ] }""");
        Assert.Contains("csv", ctx.ReporterTypes);
        Assert.Contains("sqlite", ctx.ReporterTypes);
    }
}
