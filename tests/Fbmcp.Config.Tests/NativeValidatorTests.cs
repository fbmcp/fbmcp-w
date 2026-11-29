// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbmcp.Config.Validation;
using Fbmcp.Native.Fbmp;

namespace Fbmcp.Config.Tests;

public sealed class NativeValidatorTests : IDisposable
{
    private readonly TestFiles _files = new();

    public void Dispose() => _files.Dispose();

    private IReadOnlyList<ConfigIssue> Native(string json)
    {
        var wf = _files.LoadWorkflow("wf", json);
        Assert.False(wf.HasErrors, string.Join("; ", wf.Issues));
        return NativeValidator.ValidateWorkflow(wf);
    }

    [Fact]
    public void The_example_workflow_passes_the_native_checks() =>
        Assert.Empty(NativeValidator.ValidateWorkflow(ConfigLoader.LoadWorkflow(TestFiles.Example("workflows/driver-logs.json"))));

    [Fact]
    public void An_unknown_parser_is_an_error() =>
        Assert.Contains(Native(TestFiles.MinimalWorkflow(parse: """{ "parser": "no_such_parser" }""")), i => i.Path == "parse.parser");

    [Fact]
    public void A_pattern_fbmp_rejects_is_an_error() =>
        Assert.Contains(Native(TestFiles.MinimalWorkflow(parse: """{ "parser": "pattern", "settings": { "pattern": "%{unclosed" } }""")),
            i => i.Severity == IssueSeverity.Error && i.Path.StartsWith("parse", StringComparison.Ordinal));

    [Fact]
    public void An_invalid_regex_is_an_error() =>
        Assert.Contains(Native(TestFiles.MinimalWorkflow(parse: """{ "parser": "lines", "filter": { "regex": "([" } }""")),
            i => i.Severity == IssueSeverity.Error && i.Path.StartsWith("parse", StringComparison.Ordinal));

    [Fact]
    public void An_unknown_reporter_type_is_an_error() =>
        Assert.Contains(Native("""
            { "id": "wf", "report": { "input": { "fields": [ { "name": "ts" } ] }, "reporters": [ { "type": "carrier_pigeon" } ] } }
            """), i => i.Severity == IssueSeverity.Error && i.Path.StartsWith("report", StringComparison.Ordinal));

    [Fact]
    public void A_report_config_fbmdr_rejects_is_an_error() =>
        Assert.Contains(Native("""
            { "id": "wf", "report": { "input": { "fields": [ { "name": "ts", "type": "not_a_type" } ] }, "reporters": [ { "type": "null" } ] } }
            """), i => i.Severity == IssueSeverity.Error && i.Path == "report");

    [Fact]
    public void A_compiled_filter_keeps_the_right_records()
    {
        // Every operator, combined: WARN or ERROR lines that mention "timeout" in any case,
        // not from a "db" logger, with a msg, before 10:00:03.
        var filter = new FilterNode
        {
            And =
            [
                new FilterNode { Or = [new FilterNode { Attribute = "level", EqualTo = "WARN" }, new FilterNode { Attribute = "level", Regex = "^ERR" }] },
                new FilterNode { Contains = "TIMEOUT", CaseInsensitive = true },
                new FilterNode { Not = new FilterNode { Attribute = "logger", Prefix = "db" } },
                new FilterNode { Attribute = "msg", Exists = true },
                new FilterNode { TimeRange = new TimeRangeConfig { From = Ns(0), To = Ns(3) } },
                new FilterNode { All = true },
            ],
        };
        const string log =
            "2026-11-29T10:00:00Z [WARN] t1 app: timeout one\n" +
            "2026-11-29T10:00:01Z [ERROR] t1 db: timeout two\n" +
            "2026-11-29T10:00:02Z [ERROR] t2 app: Timeout three\n" +
            "2026-11-29T10:00:03Z [ERROR] t2 app: timeout four\n" +
            "2026-11-29T10:00:04Z [INFO] t2 app: timeout five\n";

        using var ctx = new FbmpContext();
        using FbmpFilter compiled = NativeMapping.CompileFilter(filter)!;
        using var session = new FbmpSession(ctx, "pattern",
            new Dictionary<string, string> { ["pattern"] = "%{ts:iso8601} [%{level}] %{thread} %{logger}: %{msg}" }, compiled);
        using FbmpResults r = session.ParseMemory("x.log", Encoding.UTF8.GetBytes(log));

        Assert.Equal(["timeout one", "Timeout three"], r.Select(rec => rec.GetString("msg")));

        static long Ns(int second) =>
            new DateTimeOffset(2026, 11, 29, 10, 0, second, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000;
    }

    [Fact]
    public void None_keeps_nothing()
    {
        using var ctx = new FbmpContext();
        using FbmpFilter none = NativeMapping.CompileFilter(new FilterNode { None = true })!;
        using var session = new FbmpSession(ctx, "lines", filter: none);
        using FbmpResults r = session.ParseMemory("x", "a\nb\n"u8.ToArray());
        Assert.Equal(0, r.Count);
    }
}
