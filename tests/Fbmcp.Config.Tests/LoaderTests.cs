// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Validation;

namespace Fbmcp.Config.Tests;

public sealed class LoaderTests : IDisposable
{
    private readonly TestFiles _files = new();

    public void Dispose() => _files.Dispose();

    private static LoadOptions Env(params (string Key, string Value)[] vars) =>
        new() { Environment = vars.ToDictionary(v => v.Key, v => v.Value) };

    [Fact]
    public void Without_a_config_file_the_defaults_are_used()
    {
        string missing = Path.Combine(_files.Root, "fbmcp.json");
        var loaded = ConfigLoader.LoadInstance(null, Env((ConfigLoader.ConfigPathVariable, missing)) with { });

        // FBMCP_CONFIG names a file explicitly, so a missing file is an error...
        Assert.True(loaded.HasErrors);

        // ...but the default ./fbmcp.json may be missing.
        string cwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = _files.Root;
            var defaults = ConfigLoader.LoadInstance(null);
            Assert.Equal("(defaults)", defaults.Source);
            Assert.False(defaults.HasErrors);
            Assert.Equal("./workflows", defaults.Config!.WorkflowsDir);
            Assert.Equal(4, defaults.Config.Runtime.MaxConcurrentRuns);
        }
        finally
        {
            Environment.CurrentDirectory = cwd;
        }
    }

    [Fact]
    public void Missing_sections_keep_their_defaults()
    {
        var wf = _files.LoadWorkflow("wf", """{ "id": "wf", "parse": { "options": { "keepMalformed": true } } }""");

        WorkflowConfig c = wf.Config!;
        Assert.True(c.Parse.Options.KeepMalformed);
        Assert.True(c.Parse.Options.LineNumbers);
        Assert.True(c.Parse.Options.Multiline);
        Assert.NotNull(c.Extract.Match);
        Assert.Empty(c.Extract.Match.Extensions);
        Assert.Equal("lines", c.Parse.Parser);
        Assert.Equal(DuplicateAttributes.First, c.Bridge.DuplicateAttributes);
    }

    [Fact]
    public void Comments_and_trailing_commas_are_allowed()
    {
        var wf = _files.LoadWorkflow("wf", """
            // a comment
            { "id": "wf", /* inline */ "extract": { "kind": "cab", }, }
            """);

        Assert.False(wf.HasErrors, string.Join("; ", wf.Issues));
        Assert.Equal(ArchiveKind.Cab, wf.Config!.Extract.Kind);
    }

    [Fact]
    public void An_unknown_key_is_an_error_with_its_path()
    {
        var wf = _files.LoadWorkflow("wf", """{ "id": "wf", "extract": { "kidn": "zip" } }""");

        ConfigIssue issue = Assert.Single(wf.Issues);
        Assert.Equal(IssueSeverity.Error, issue.Severity);
        Assert.Contains("kidn", issue.ToString(), StringComparison.Ordinal);
        Assert.Null(wf.Config);
    }

    [Fact]
    public void A_wrong_type_is_an_error_with_its_path()
    {
        var wf = _files.LoadWorkflow("wf", """{ "id": "wf", "extract": { "context": { "threads": "many" } } }""");

        ConfigIssue issue = Assert.Single(wf.Issues);
        Assert.Equal("extract.context.threads", issue.Path);
    }

    [Fact]
    public void An_unknown_enum_value_is_an_error()
    {
        var wf = _files.LoadWorkflow("wf", """{ "id": "wf", "extract": { "kind": "rar" } }""");
        Assert.Equal("extract.kind", Assert.Single(wf.Issues).Path);
    }

    [Fact]
    public void Invalid_json_reports_the_line()
    {
        var wf = _files.LoadWorkflow("wf", "{\n  \"id\": \"wf\",\n  oops\n}");
        Assert.Contains("line 3", Assert.Single(wf.Issues).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Environment_overrides_match_keys_case_insensitively()
    {
        var wf = _files.LoadWorkflow("driver-logs", TestFiles.MinimalWorkflow("driver-logs"), Env(
            ("FBMCP__WORKFLOWS__DRIVER_LOGS__EXTRACT__KIND", "cab"),
            ("FBMCP__WORKFLOWS__DRIVER_LOGS__PARSE__OPTIONS__MAXRECORDS", "5"),
            ("FBMCP__WORKFLOWS__OTHER__EXTRACT__KIND", "cabWithZip")));

        Assert.False(wf.HasErrors, string.Join("; ", wf.Issues));
        Assert.Equal(ArchiveKind.Cab, wf.Config!.Extract.Kind);
        Assert.Equal(5UL, wf.Config.Parse.Options.MaxRecords);
        Assert.Equal(LayerNames.Environment, wf.Sources["extract.kind"]);
        Assert.Equal(LayerNames.Environment, wf.Sources["parse.options.maxRecords"]);
    }

    [Fact]
    public void An_environment_override_of_an_unknown_key_is_an_error()
    {
        var wf = _files.LoadWorkflow("wf", TestFiles.MinimalWorkflow(), Env(("FBMCP__WORKFLOWS__WF__EXTRACT__NOPE", "1")));

        ConfigIssue issue = Assert.Single(wf.Issues);
        Assert.Contains("unknown key 'NOPE'", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Instance_overrides_do_not_see_workflow_variables()
    {
        string file = _files.Write("fbmcp.json", """{ "audit": { "allowUnsigned": true } }""");
        var loaded = ConfigLoader.LoadInstance(file, Env(
            ("FBMCP__RUNTIME__MAXCONCURRENTRUNS", "3"),
            ("FBMCP__WORKFLOWS__WF__EXTRACT__KIND", "cab")));

        Assert.False(loaded.HasErrors, string.Join("; ", loaded.Issues));
        Assert.Equal(3, loaded.Config!.Runtime.MaxConcurrentRuns);
    }

    [Fact]
    public void Set_values_are_parsed_as_json_when_they_look_like_json()
    {
        var wf = _files.LoadWorkflow("wf", TestFiles.MinimalWorkflow(), new LoadOptions
        {
            Sets =
            [
                "parse.options.maxRecords=7",
                "extract.match.recursive=true",
                """extract.match.extensions=[".a", ".b"]""",
                "extract.folder=logs/x64",
                "parse.settings.time_keys=when",
            ],
        });

        Assert.False(wf.HasErrors, string.Join("; ", wf.Issues));
        WorkflowConfig c = wf.Config!;
        Assert.Equal(7UL, c.Parse.Options.MaxRecords);
        Assert.True(c.Extract.Match.Recursive);
        Assert.Equal([".a", ".b"], c.Extract.Match.Extensions);
        Assert.Equal("logs/x64", c.Extract.Folder);
        Assert.Equal("when", c.Parse.Settings["time_keys"]);
        Assert.Equal(LayerNames.CommandLine, wf.Sources["extract.folder"]);
    }

    [Fact]
    public void An_object_given_with_set_replaces_the_object_in_the_file()
    {
        var wf = _files.LoadWorkflow("wf", """
            { "id": "wf", "parse": { "filter": { "and": [ { "contains": "a" } ] }, "settings": { "time_keys": "t", "x": "1" } } }
            """, new LoadOptions { Sets = ["""parse.filter={"regex":"time.ut"}""", """parse.settings={"time_keys":"when"}"""] });

        Assert.False(wf.HasErrors, string.Join("; ", wf.Issues));
        Assert.Equal("time.ut", wf.Config!.Parse.Filter!.Regex);
        Assert.Null(wf.Config.Parse.Filter.And);
        Assert.Equal(new Dictionary<string, string> { ["time_keys"] = "when" }, wf.Config.Parse.Settings);
        Assert.Equal(LayerNames.CommandLine, wf.Sources["parse.filter.regex"]);
        Assert.DoesNotContain("parse.filter.and", wf.Sources.Keys);
    }

    [Fact]
    public void Layers_apply_in_order_file_remote_env_cli()
    {
        var remote = new JsonObject
        {
            ["extract"] = new JsonObject { ["kind"] = "cab", ["folder"] = "remote" },
            ["description"] = "remote",
        };
        var wf = _files.LoadWorkflow("wf", """{ "id": "wf", "description": "file", "extract": { "folder": "file", "ioMode": "map" } }""",
            new LoadOptions
            {
                Remote = remote,
                Environment = new Dictionary<string, string> { ["FBMCP__WORKFLOWS__WF__EXTRACT__FOLDER"] = "env" },
                Sets = ["extract.kind=zipWithCab"],
            });

        WorkflowConfig c = wf.Config!;
        Assert.Equal("remote", c.Description);
        Assert.Equal("env", c.Extract.Folder);
        Assert.Equal(ArchiveKind.ZipWithCab, c.Extract.Kind);
        Assert.Equal(IoMode.Map, c.Extract.IoMode);
        Assert.Equal(LayerNames.LocalFile, wf.Sources["extract.ioMode"]);
        Assert.Equal(LayerNames.Remote, wf.Sources["description"]);
        Assert.Equal(LayerNames.Environment, wf.Sources["extract.folder"]);
        Assert.Equal(LayerNames.CommandLine, wf.Sources["extract.kind"]);
    }

    [Fact]
    public void A_value_that_replaces_a_subtree_drops_the_old_sources()
    {
        var sources = new Dictionary<string, string>();
        ConfigLayers.Merge(
        [
            new ConfigLayer("a", new JsonObject { ["x"] = new JsonObject { ["y"] = 1, ["z"] = 2 } }),
            new ConfigLayer("b", new JsonObject { ["x"] = 3 }),
        ], sources);

        Assert.Equal(new Dictionary<string, string> { ["x"] = "b" }, sources);
    }

    [Fact]
    public void Env_references_stay_in_the_config_and_are_replaced_in_the_resolved_copy()
    {
        string file = _files.Write("fbmcp.json", """
            { "audit": { "hmacKey": "${env:KEY}", "dir": "${env:AUDIT_DIR:-./audit-default}" } }
            """);

        var loaded = ConfigLoader.LoadInstance(file, Env(("KEY", "secret-value")));

        Assert.Equal("${env:KEY}", loaded.Config!.Audit.HmacKey);
        Assert.Equal("secret-value", loaded.Resolved!.Audit.HmacKey);
        Assert.Equal("./audit-default", loaded.Resolved.Audit.Dir);
        Assert.DoesNotContain("secret-value", loaded.Canonical, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_env_reference_is_an_error_that_does_not_reveal_values()
    {
        string file = _files.Write("fbmcp.json", """{ "audit": { "hmacKey": "${env:NOT_SET}" } }""");

        var loaded = ConfigLoader.LoadInstance(file, Env());

        ConfigIssue issue = Assert.Single(loaded.Issues);
        Assert.Equal("audit.hmacKey", issue.Path);
        Assert.Contains("NOT_SET", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parser_settings_accept_numbers_booleans_and_lists()
    {
        var wf = _files.LoadWorkflow("wf", """
            { "id": "wf", "parse": { "parser": "csv", "settings": { "header": false, "year": 2024, "columns": ["ts=0", "msg=2"] } } }
            """);

        Dictionary<string, string> s = wf.Config!.Parse.Settings;
        Assert.Equal("false", s["header"]);
        Assert.Equal("2024", s["year"]);
        Assert.Equal("ts=0,msg=2", s["columns"]);
    }

    [Fact]
    public void A_list_setting_item_with_a_comma_is_an_error()
    {
        var wf = _files.LoadWorkflow("wf", """{ "id": "wf", "parse": { "settings": { "columns": ["a,b"] } } }""");
        Assert.Contains("comma", Assert.Single(wf.Issues).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Time_ranges_accept_iso_strings_and_nanoseconds()
    {
        var wf = _files.LoadWorkflow("wf", """
            { "id": "wf", "parse": { "filter": { "timeRange": { "from": "2026-11-29T10:00:00Z", "to": 1795946400000000001 } } } }
            """);

        TimeRangeConfig r = wf.Config!.Parse.Filter!.TimeRange!;
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000, r.From);
        Assert.Equal(1795946400000000001, r.To);
    }
}
