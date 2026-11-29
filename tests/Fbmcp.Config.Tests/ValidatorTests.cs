// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Loading;
using Fbmcp.Config.Validation;

namespace Fbmcp.Config.Tests;

public sealed class ValidatorTests : IDisposable
{
    private readonly TestFiles _files = new();

    public void Dispose() => _files.Dispose();

    private List<ConfigIssue> Workflow(string json, string id = "wf")
    {
        var wf = _files.LoadWorkflow(id, json);
        Assert.False(wf.Config is null, string.Join("; ", wf.Issues));
        return [.. wf.Issues, .. ConfigValidator.ValidateWorkflow(wf)];
    }

    private List<ConfigIssue> Instance(string json, params (string, string)[] env)
    {
        string file = _files.Write("fbmcp.json", json);
        var loaded = ConfigLoader.LoadInstance(file, new() { Environment = env.ToDictionary(e => e.Item1, e => e.Item2) });
        return [.. loaded.Issues, .. ConfigValidator.ValidateInstance(loaded)];
    }

    private static void HasError(IEnumerable<ConfigIssue> issues, string path, string? text = null) =>
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Path == path
                                     && (text is null || i.Message.Contains(text, StringComparison.Ordinal)));

    private static void HasWarning(IEnumerable<ConfigIssue> issues, string path) =>
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Warning && i.Path == path);

    [Fact]
    public void The_example_configs_are_valid()
    {
        var env = new Dictionary<string, string> { ["FBMCP_AUDIT_KEY"] = new string('k', 32) };
        var instance = ConfigLoader.LoadInstance(TestFiles.Example("fbmcp.json"), new() { Environment = env });
        Assert.Empty(instance.Issues.Concat(ConfigValidator.ValidateInstance(instance)));

        var wf = ConfigLoader.LoadWorkflow(TestFiles.Example("workflows/driver-logs.json"));
        Assert.Empty(wf.Issues.Concat(ConfigValidator.ValidateWorkflow(wf)));
    }

    [Fact]
    public void A_minimal_workflow_is_valid() => Assert.Empty(Workflow(TestFiles.MinimalWorkflow()));

    [Fact]
    public void The_id_must_match_the_file_name() =>
        HasError(Workflow(TestFiles.MinimalWorkflow("other")), "id", "does not match");

    [Fact]
    public void The_id_must_be_a_valid_id() =>
        HasError(Workflow(TestFiles.MinimalWorkflow("Bad Id"), "wf"), "id", "lower-case");

    [Theory]
    [InlineData("""{ "contains": "a", "prefix": "b" }""", "parse.filter", "2 operators")]
    [InlineData("""{ "attribute": "level" }""", "parse.filter", "needs one operator")]
    [InlineData("""{ "and": [] }""", "parse.filter.and", "must not be empty")]
    [InlineData("""{ "exists": true }""", "parse.filter.attribute", "required")]
    [InlineData("""{ "all": false }""", "parse.filter.all", "must be true")]
    [InlineData("""{ "or": [ { "contains": "a" }, { "not": { "timeRange": { "from": 5, "to": 5 } } } ] }""", "parse.filter.or[1].not.timeRange", "before")]
    public void Bad_filters_are_errors(string filter, string path, string text) =>
        HasError(Workflow(TestFiles.MinimalWorkflow(parse: $$"""{ "parser": "lines", "filter": {{filter}} }""")), path, text);

    [Fact]
    public void A_good_nested_filter_is_valid() =>
        Assert.Empty(Workflow(TestFiles.MinimalWorkflow(parse: """
            { "parser": "lines", "filter": { "and": [
                { "or": [ { "attribute": "level", "equals": "WARN" }, { "regex": "^E", "attribute": "level" } ] },
                { "not": { "prefix": "#" } },
                { "attribute": "msg", "exists": true },
                { "timeRange": { "from": "2026-01-01T00:00:00Z", "to": "2027-01-01T00:00:00Z" } } ] } }
            """)));

    [Fact]
    public void The_pattern_parser_needs_a_pattern() =>
        HasError(Workflow(TestFiles.MinimalWorkflow(parse: """{ "parser": "pattern" }""")), "parse.settings.pattern");

    [Fact]
    public void An_unknown_setting_of_a_built_in_parser_is_a_warning() =>
        HasWarning(Workflow(TestFiles.MinimalWorkflow(parse: """{ "parser": "jsonl", "settings": { "timekeys": "t" } }""")), "parse.settings.timekeys");

    [Fact]
    public void Settings_of_plugin_parsers_are_not_checked() =>
        Assert.Empty(Workflow(TestFiles.MinimalWorkflow(parse: """{ "parser": "my_plugin", "settings": { "anything": "x" } }""")));

    [Theory]
    [InlineData("""{ "parser": "csv", "settings": { "header": "maybe" } }""", "parse.settings.header")]
    [InlineData("""{ "parser": "csv", "settings": { "delimiter": "ab" } }""", "parse.settings.delimiter")]
    [InlineData("""{ "parser": "csv", "settings": { "quote": "" } }""", "parse.settings.quote")]
    [InlineData("""{ "parser": "syslog", "settings": { "year": "last" } }""", "parse.settings.year")]
    [InlineData("""{ "parser": "lines", "context": { "maxCpuPercent": 101 } }""", "parse.context.maxCpuPercent")]
    [InlineData("""{ "parser": "lines", "plugins": [ "no/such/plugin.dylib" ] }""", "parse.plugins[0]")]
    public void Bad_parse_settings_are_errors(string parse, string path) =>
        HasError(Workflow(TestFiles.MinimalWorkflow(parse: parse)), path);

    [Theory]
    [InlineData("""{ "format": "rar" }""", "extract.format")]
    [InlineData("""{ "innerFormat": "zip" }""", "extract.innerFormat")]
    [InlineData("""{ "context": { "threads": -1 } }""", "extract.context.threads")]
    public void Bad_extract_settings_are_errors(string extract, string path) =>
        HasError(Workflow(TestFiles.MinimalWorkflow(extra: $$""", "extract": {{extract}}""")), path);

    [Theory]
    [InlineData("""{ "nested": { "innerDetect": "magic" } }""", "extract.nested")]
    [InlineData("""{ "strategy": "locations", "callback": { "serial": true } }""", "extract.callback")]
    [InlineData("""{ "folderOutput": { "durable": true } }""", "extract.folderOutput")]
    [InlineData("""{ "match": { "extensions": [ "log" ] } }""", "extract.match.extensions[0]")]
    [InlineData("""{ "callback": { "chunkSizeKb": 64 } }""", "extract.callback.chunkSizeKb")]
    public void Settings_that_have_no_effect_are_warnings(string extract, string path) =>
        HasWarning(Workflow(TestFiles.MinimalWorkflow(extra: $$""", "extract": {{extract}}""")), path);

    [Fact]
    public void The_report_needs_reporters_and_fields()
    {
        var issues = Workflow("""{ "id": "wf", "report": { "input": { "fields": [] } } }""");
        HasError(issues, "report.reporters");
        HasError(issues, "report.input.fields");
    }

    [Fact]
    public void The_report_input_format_must_be_ndjson() =>
        HasError(Workflow("""
            { "id": "wf", "report": { "input": { "format": "json", "fields": [ { "name": "ts" } ] }, "reporters": [ { "type": "null" } ] } }
            """), "report.input.format");

    [Fact]
    public void Report_fields_outside_the_bridge_record_are_warnings()
    {
        var issues = Workflow("""
            { "id": "wf", "report": { "input": { "fields": [ { "name": "level" }, { "name": "r", "path": "$.raw" }, { "name": "ts" } ] },
              "reporters": [ { "type": "null" } ] } }
            """);

        HasWarning(issues, "report.input.fields[0]");
        HasWarning(issues, "report.input.fields[1]");
        Assert.DoesNotContain(issues, i => i.Path == "report.input.fields[2]");
    }

    [Fact]
    public void The_instance_needs_an_hmac_key_unless_unsigned_is_allowed()
    {
        HasError(Instance("{}"), "audit.hmacKey");
        Assert.DoesNotContain(Instance("""{ "audit": { "allowUnsigned": true } }"""), i => i.Severity == IssueSeverity.Error);
        Assert.Empty(Instance("""{ "audit": { "hmacKey": "${env:K}" } }""", ("K", new string('k', 32))));
    }

    [Fact]
    public void A_secret_in_clear_text_is_a_warning() =>
        HasWarning(Instance("""{ "audit": { "hmacKey": "0123456789abcdef0123456789abcdef" } }"""), "audit.hmacKey");

    [Fact]
    public void Remote_mode_needs_a_url_a_token_and_input_roots()
    {
        var issues = Instance("""{ "audit": { "allowUnsigned": true }, "remote": { "enabled": true, "baseUrl": "http://api.example.test" } }""");

        HasError(issues, "remote.baseUrl", "https");
        HasError(issues, "remote.auth.token");
        HasError(issues, "runtime.allowedInputRoots");
    }

    [Fact]
    public void Remote_mode_allows_http_on_localhost()
    {
        var issues = Instance($$"""
            { "audit": { "allowUnsigned": true },
              "runtime": { "allowedInputRoots": [ {{System.Text.Json.JsonSerializer.Serialize(_files.Root)}} ] },
              "remote": { "enabled": true, "baseUrl": "http://localhost:8080", "auth": { "token": "${env:T}" }, "workflows": [ "wf" ] } }
            """, ("T", "token"));

        Assert.DoesNotContain(issues, i => i.Severity == IssueSeverity.Error);
    }
}
