// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Config.Native;

namespace Fbmcp.Pipeline.Tests;

/// <summary>row_hash and row_simhash (docs/plan.md, 10.3), against the vectors fbmcp-c checks too.</summary>
public sealed class RowHashTests : IDisposable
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
    public void Masking_keeps_the_statement_and_drops_what_changes()
    {
        Assert.Equal("<ts> [error] worker-<num>: timeout after <num>s", RowHashes.Mask("2026-11-30T10:00:00Z [ERROR] worker-3: timeout after 30s"));
        Assert.Equal(ReportColumns.Standard.Select(c => c.Name).TakeLast(8),
            ["event_ts", "event_date", "event_time", "event_attrs", "inner_archive", "row_hash", "row_simhash", "hash_version"]);
    }
}
