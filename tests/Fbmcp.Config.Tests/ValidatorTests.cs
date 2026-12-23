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

    /// <summary>Validates an instance config; an "instanceId" is added when the JSON has none.</summary>
    private List<ConfigIssue> Instance(string json, params (string, string)[] env)
    {
        if (!json.Contains("\"instanceId\"", StringComparison.Ordinal))
        {
            int brace = json.IndexOf('{', StringComparison.Ordinal);
            json = json[..(brace + 1)] + " \"instanceId\": \"test-1\", " + json[(brace + 1)..].TrimStart() switch
            {
                "}" => "\"schemaVersion\": 1 }",
                var rest => rest,
            };
        }
        string file = _files.Write("fbmcp.json", json);
        var loaded = ConfigLoader.LoadInstance(file, new() { Environment = env.ToDictionary(e => e.Item1, e => e.Item2) });
        return [.. loaded.Issues, .. ConfigValidator.ValidateInstance(loaded)];
    }

    private static void HasError(IEnumerable<ConfigIssue> issues, string path, string? text = null) =>
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Path == path
                                     && (text is null || i.Message.Contains(text, StringComparison.Ordinal)));

    private static void HasWarning(IEnumerable<ConfigIssue> issues, string path, string? text = null) =>
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Warning && i.Path == path
                                     && (text is null || i.Message.Contains(text, StringComparison.Ordinal)));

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
    [InlineData("""{ "parser": "lines", "context": { "memoryBudgetPercent": 101 } }""", "parse.context.memoryBudgetPercent")]
    [InlineData("""{ "parser": "lines", "plugins": [ "no/such/plugin.dylib" ] }""", "parse.plugins[0]")]
    public void Bad_parse_settings_are_errors(string parse, string path) =>
        HasError(Workflow(TestFiles.MinimalWorkflow(parse: parse)), path);

    [Theory]
    [InlineData("""{ "format": "rar" }""", "extract.format")]
    [InlineData("""{ "context": { "memoryBudgetPercent": -1 } }""", "extract.context.memoryBudgetPercent")]
    [InlineData("""{ "innerFormat": "zip" }""", "extract.innerFormat")]
    [InlineData("""{ "context": { "threads": -1 } }""", "extract.context.threads")]
    public void Bad_extract_settings_are_errors(string extract, string path) =>
        HasError(Workflow(TestFiles.MinimalWorkflow(extra: $$""", "extract": {{extract}}""")), path);

    [Theory]
    [InlineData("""{ "nested": { "innerDetect": "magic" } }""", "extract.nested")]
    [InlineData("""{ "strategy": "locations", "callback": { "serial": true } }""", "extract.callback")]
    [InlineData("""{ "folderOutput": { "durable": true } }""", "extract.folderOutput")]
    [InlineData("""{ "match": { "extensions": [ "log" ] } }""", "extract.match.extensions[0]")]
    [InlineData("""{ "callback": { "chunked": false, "chunkSizeKb": 64 } }""", "extract.callback.chunkSizeKb")]
    public void Settings_that_have_no_effect_are_warnings(string extract, string path) =>
        HasWarning(Workflow(TestFiles.MinimalWorkflow(extra: $$""", "extract": {{extract}}""")), path);

    // A pulled config is written back with every default, so an xlsx workflow comes back with an empty match block.
    [Fact]
    public void An_empty_match_block_is_fine_for_a_workbook() =>
        Assert.DoesNotContain(Workflow(TestFiles.MinimalWorkflow(parse: """{ "parser": "csv" }""", extra: """
            , "extract": { "kind": "xlsx", "match": { "extensions": [], "globs": [], "pathGlobs": [], "recursive": false, "caseSensitive": false } }
            """)), i => i.Path == "extract.match");

    [Fact]
    public void A_workbook_picks_its_inputs_by_name_but_not_by_path()
    {
        var issues = Workflow(TestFiles.MinimalWorkflow(parse: """{ "parser": "csv" }""", extra: """
            , "extract": { "kind": "xlsx", "match": { "globs": [ "grades*.xlsx" ], "pathGlobs": [ "a/*" ], "recursive": true } }
            """));
        Assert.DoesNotContain(issues, i => i.Path == "extract.match.globs");
        HasError(issues, "extract.match.pathGlobs", "use globs");
        HasError(issues, "extract.match.recursive", "not archives");
    }

    [Fact]
    public void The_report_needs_reporters() =>
        HasError(Workflow("""{ "id": "wf", "report": { "attributes": [ "level" ] } }"""), "report.reporters");

    [Fact]
    public void The_report_input_format_must_be_ndjson() =>
        HasError(Workflow("""
            { "id": "wf", "report": { "input": { "format": "json" }, "reporters": [ { "type": "null" } ] } }
            """), "report.input.format");

    [Fact]
    public void Report_fields_are_set_by_fbmcp_w() =>
        HasError(Workflow("""
            { "id": "wf", "report": { "input": { "fields": [ { "name": "level" } ] }, "reporters": [ { "type": "null" } ] } }
            """), "report.input.fields");

    [Fact]
    public void Attributes_must_be_unique_names_that_are_not_standard_columns()
    {
        var issues = Workflow("""
            { "id": "wf", "report": { "attributes": [ "level", "file", "a b", "level", 3 ], "reporters": [ { "type": "null" } ] } }
            """);

        Assert.DoesNotContain(issues, i => i.Path == "report.attributes[0]");
        HasError(issues, "report.attributes[1]");
        HasError(issues, "report.attributes[2]");
        HasError(issues, "report.attributes[3]");
        HasError(issues, "report.attributes[4]");
    }

    [Fact]
    public void The_instance_needs_a_valid_instance_id()
    {
        HasError(Instance("""{ "instanceId": "", "audit": { "allowUnsigned": true } }"""), "instanceId", "required");
        HasError(Instance("""{ "instanceId": "has space", "audit": { "allowUnsigned": true } }"""), "instanceId");
        HasError(Instance("""{ "instanceId": "a/b", "audit": { "allowUnsigned": true } }"""), "instanceId");
        Assert.DoesNotContain(Instance("""{ "instanceId": "lab-mac_01.a", "audit": { "allowUnsigned": true } }"""),
            i => i.Severity == IssueSeverity.Error);
    }

    [Fact]
    public void A_missing_instance_id_is_an_error()
    {
        string file = _files.Write("fbmcp.json", """{ "audit": { "allowUnsigned": true } }""");
        var loaded = ConfigLoader.LoadInstance(file, new());
        HasError(ConfigValidator.ValidateInstance(loaded), "instanceId", "required");
    }

    [Fact]
    public void Cycle_settings_are_checked()
    {
        var issues = Instance("""
            { "audit": { "allowUnsigned": true }, "backup": { "dir": "" },
              "cycle": { "patterns": [ "a/*.cab" ], "settleSec": -1, "intervalSec": 5 } }
            """);
        HasError(issues, "backup.dir");
        HasError(issues, "cycle.patterns[0]");
        HasError(issues, "cycle.settleSec");
        HasError(issues, "cycle.intervalSec");

        HasError(Instance("""{ "audit": { "allowUnsigned": true }, "cycle": { "intervalSec": 60 } }"""), "cycle.inputDir");
        HasWarning(Instance("""{ "audit": { "allowUnsigned": true }, "cycle": { "inputDir": "./nowhere" } }"""), "cycle.inputDir");
    }

    [Fact]
    public void Terminal_settings_are_checked()
    {
        HasError(Workflow(WithSection("terminal", """{ "source": "archiveName" }""")), "terminal.pattern", "required");
        HasError(Workflow(WithSection("terminal", """{ "source": "archiveName", "pattern": "(" }""")), "terminal.pattern", "not a valid regex");
        HasError(Workflow(WithSection("terminal", """{ "source": "archiveName", "pattern": "^ArchMan_\\d+" }""")), "terminal.pattern", "group");
        Assert.DoesNotContain(Workflow(WithSection("terminal", """{ "source": "archiveName", "pattern": "^ArchMan_(?<terminal>\\d+)_" }""")),
            i => i.Path.StartsWith("terminal", StringComparison.Ordinal));

        var file = Workflow(WithSection("terminal", """{ "source": "archiveFile", "pattern": "(\\w+)", "maxFileKb": 0, "archive": { "match": "", "name": "a/b.cab" } }"""));
        HasError(file, "terminal.file");
        HasError(file, "terminal.maxFileKb");
        HasError(file, "terminal.archive.match");
        HasError(file, "terminal.archive.name");

        HasError(Workflow(WithSection("terminal", """
            { "source": "archiveFile", "pattern": "(\\w+)", "file": "t.ini", "archive": { "match": "^(?<set>A_\\d+)_", "name": "{other}.cab" } }
            """)), "terminal.archive.name", "{other}");
        Assert.DoesNotContain(Workflow(WithSection("terminal", """
            { "source": "archiveFile", "pattern": "(\\w+)", "file": "t.ini", "archive": { "match": "^(?<set>A_\\d+)_", "name": "{set}_CONFIG.cab" } }
            """)), i => i.Path.StartsWith("terminal", StringComparison.Ordinal));
        HasError(Workflow(WithSection("terminal", """{ "onMissing": { "action": "value" } }""")), "terminal.onMissing.value");
        HasWarning(Workflow(WithSection("terminal", """{ "source": "machineName", "pattern": "x" }""")), "terminal.pattern");
    }

    [Fact]
    public void Summary_settings_are_checked()
    {
        var issues = Workflow(WithSection("summary", """{ "groupBy": [ "terminal", "host", "attrs.level", "attrs.level", "attrs.matched" ], "reporters": [ { "path": "x" } ] }"""));
        Assert.DoesNotContain(issues, i => i.Path == "summary.groupBy[0]");
        HasError(issues, "summary.groupBy[1]");
        Assert.DoesNotContain(issues, i => i.Path == "summary.groupBy[2]");
        HasError(issues, "summary.groupBy[3]", "twice");
        HasError(issues, "summary.groupBy[4]", "clashes");
        HasError(issues, "summary.reporters[0]");
        HasError(Workflow(WithSection("summary", """{ "groupBy": [] }""")), "summary.groupBy");
    }

    /// <summary>A csv workflow over student rows with the given dataset block and extra sections.</summary>
    private static string StudentWorkflow(string dataset, string extra = "") => $$"""
        {
          "schemaVersion": 10,
          "id": "wf",
          "parse": { "parser": "csv", "settings": { "time_keys": "enrolled" } },
          "report": { "attributes": [ "student_id", "school", "name", "age" ], "reporters": [ { "type": "null" } ] },
          "dataset": {{dataset}}{{extra}}
        }
        """;

    [Fact]
    public void A_dataset_describes_the_rows()
    {
        Assert.Empty(Workflow(StudentWorkflow("""
            { "shape": "records", "key": "student_id",
              "fields": { "student_id": "id", "school": "dimension", "name": "personal", "age": "measure" },
              "source": { "label": "School" } }
            """)));
    }

    [Fact]
    public void Dataset_settings_are_checked()
    {
        var issues = Workflow(StudentWorkflow("""
            { "shape": "records", "key": "school",
              "fields": { "school": "dimension", "phone": "personal", "notes": "text", "enrolled": "time", "left": "time" },
              "source": { "label": "" }, "labels": { "one": "student", "many": "" },
              "subject": { "field": "phone", "label": "" } }
            """));
        HasError(issues, "dataset.key", "must be id");
        HasError(issues, "dataset.fields.phone", "report.attributes");
        HasWarning(issues, "dataset.fields.notes", "never sees it");
        HasError(issues, "dataset.fields", "at most one time field");
        HasWarning(issues, "dataset.fields", "no time axis");
        HasError(issues, "dataset.source.label");
        HasError(issues, "dataset.labels.many");
        HasError(issues, "dataset.subject.label");
        HasError(Workflow(StudentWorkflow("""{ "subject": { "field": "Missing", "label": "Student" } }""")), "dataset.subject.field", "report.attributes");
        Assert.DoesNotContain(issues, i => i.Path == "dataset.labels.one");

        HasWarning(Workflow(StudentWorkflow("""{ "shape": "measurements", "fields": { "age": "time" } }""")),
            "dataset.fields.age", "time_keys");
        HasError(Workflow(StudentWorkflow("""{ "key": "Missing" }""")), "dataset.key", "report.attributes");
    }

    [Fact]
    public void A_value_order_is_for_a_dimension_with_different_values()
    {
        string Order(string order) => StudentWorkflow($$"""{ "fields": { "school": "dimension", "age": "measure" }, "order": {{order}} }""");
        Assert.DoesNotContain(Workflow(Order("""{ "school": ["low", "mid", "high"] }""")), i => i.Path.StartsWith("dataset.order", StringComparison.Ordinal));
        HasError(Workflow(Order("""{ "age": ["a"] }""")), "dataset.order.age", "role dimension");
        HasError(Workflow(Order("""{ "school": [] }""")), "dataset.order.school", "1 to 64");
        HasError(Workflow(Order("""{ "school": ["a", "a"] }""")), "dataset.order.school", "different");
        HasError(Workflow(Order("""{ "school": ["a", " "] }""")), "dataset.order.school", "empty");
    }

    [Fact]
    public void Dedupe_needs_fbmcp_c_rows_and_stored_fields()
    {
        string ToFbmcpC(string w) => w.Replace("""{ "type": "null" }""", """{ "type": "http", "url": "https://c.example/ingest/rows" }""");
        HasError(Workflow(StudentWorkflow("""{ "shape": "records", "dedupe": true }""")), "dataset.dedupe", "/ingest/rows");
        Assert.Empty(Workflow(ToFbmcpC(StudentWorkflow("""
            { "shape": "records", "dedupe": true, "key": "student_id", "fields": { "student_id": "id", "school": "dimension", "age": "measure" } }
            """))));
        // fbmcp-c computes the totals from the rows it stores: every measure, dimension and summary attribute must reach it.
        var issues = Workflow(ToFbmcpC(StudentWorkflow("""
            { "shape": "records", "dedupe": true, "fields": { "grade": "measure", "city": "dimension" } }
            """, """
            ,
            "summary": { "groupBy": [ "terminal", "attrs.city" ] }
            """)));
        HasError(issues, "dataset.fields.grade", "computes the totals");
        HasError(issues, "dataset.fields.city", "computes the totals");
        HasError(issues, "summary.groupBy[1]", "computes the summary");
        // fbmcp-c keeps each flow instance once: a rule must send its rows.
        HasError(Workflow(ToFbmcpC(StudentWorkflow("""{ "shape": "records", "dedupe": true }""", """
            ,
            "rules": { "entries": [
              { "name": "door", "kind": "duration", "rows": false,
                "steps": [ { "filter": { "contains": "OPEN" } }, { "filter": { "contains": "CLOSED" } } ] } ] }
            """))), "rules.entries[0].rows", "needs its rows");
    }

    [Fact]
    public void A_key_may_be_a_list_of_fields()
    {
        Assert.Empty(Workflow(StudentWorkflow("""
            { "shape": "measurements", "key": [ "@source", "school", "@time" ], "fields": { "school": "dimension", "age": "measure" } }
            """)));
        var issues = Workflow(StudentWorkflow("""
            { "key": [ "school", "school", "age", "Missing" ], "fields": { "age": "measure" } }
            """));
        HasError(issues, "dataset.key", "listed twice");
        HasError(issues, "dataset.key[2]", "measure");
        HasError(issues, "dataset.key[3]", "@source or @time");
        HasError(Workflow(StudentWorkflow("""{ "key": [] }""")), "dataset.key", "at least one");
    }

    [Fact]
    public void Snapshot_mode_is_gone()
    {
        // Every read adds its rows; a dataset no longer has a mode.
        var wf = _files.LoadWorkflow("wf", StudentWorkflow("""{ "shape": "records", "mode": "snapshot" }"""));
        Assert.Null(wf.Config);
        Assert.Contains(wf.Issues, i => i.Message.Contains("mode", StringComparison.Ordinal));
    }

    [Fact]
    public void Views_are_kept_and_only_their_outline_is_checked()
    {
        Assert.DoesNotContain(Workflow(StudentWorkflow("""{ "views": [ { "kind": "measures", "title": "Any" } ] }""")),
            i => i.Path.StartsWith("dataset.views", StringComparison.Ordinal));
        HasError(Workflow(StudentWorkflow("""{ "views": [ "a chart" ] }""")), "dataset.views[0]", "JSON object");
    }

    [Fact]
    public void Personal_fields_are_never_counted()
    {
        var issues = Workflow(StudentWorkflow("""{ "key": "name", "fields": { "name": "personal" } }""", """
            ,
            "summary": { "groupBy": [ "terminal", "attrs.name" ] },
            "categories": { "entries": [ { "name": "who", "attr": "name" } ] }
            """));
        HasError(issues, "dataset.key", "personal");
        HasError(issues, "summary.groupBy[1]", "personal");
        HasError(issues, "categories.entries[0].attr", "personal");
    }

    [Fact]
    public void Category_settings_are_checked()
    {
        var issues = Workflow(WithSection("categories", """
            { "entries": [
                { "name": "kind", "attr": "level" },
                { "name": "kind", "attr": "msg" },
                { "name": "raw", "attr": "msg" },
                { "name": "level", "attr": "msg" },
                { "name": "", "attr": "" },
                { "name": "re", "attr": "msg", "regex": "(", "maxLength": 999 },
                { "name": "ruled", "attr": "msg", "rules": [ { "value": "", "regex": "" }, { "value": "x", "regex": "(" } ] } ],
              "reporters": [ { "path": "x" } ] }
            """));
        Assert.DoesNotContain(issues, i => i.Path == "categories.entries[0]");
        HasError(issues, "categories.entries[1].name", "twice");
        HasError(issues, "categories.entries[2].name", "clashes");
        HasError(issues, "categories.entries[3].name", "report attribute");
        HasError(issues, "categories.entries[4].name");
        HasError(issues, "categories.entries[4].attr");
        HasError(issues, "categories.entries[5].regex", "regex");
        HasError(issues, "categories.entries[5].maxLength");
        HasError(issues, "categories.entries[6].rules[0].value");
        HasError(issues, "categories.entries[6].rules[0].regex");
        HasError(issues, "categories.entries[6].rules[1].regex", "regex");
        HasError(issues, "categories.reporters[0]");
    }

    private static string WithSection(string key, string value) => $$"""
        { "id": "wf", "report": { "attributes": [ "level" ], "reporters": [ { "type": "null" } ] },
          "{{key}}": {{value}} }
        """;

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
    public void Derive_skipRows_group_and_rich_fields_are_checked()
    {
        string valid = """
            {
              "schemaVersion": 10,
              "id": "wf",
              "extract": { "kind": "file", "skipRows": 2 },
              "parse": { "parser": "csv", "settings": { "header": false, "columns": ["ts", "open", "close", "code", "email"], "time_keys": ["ts"] } },
              "report": { "attributes": ["open", "close", "code", "email"], "reporters": [ { "type": "null" } ] },
              "derive": [
                { "name": "symbol", "fromFile": "^(?<value>[A-Z0-9]+)-" },
                { "name": "prop_type", "fromAttr": "code", "map": { "D": "Detached" }, "fallback": "Other" },
                { "name": "ret_pct", "expr": "(close - open) / open * 100" },
                { "name": "ret_band", "fromAttr": "ret_pct", "buckets": [ { "max": 0, "label": "Down" }, { "min": 0, "label": "Up" } ] }
              ],
              "dataset": {
                "shape": "measurements",
                "group": "Trading",
                "key": "symbol",
                "fields": {
                  "symbol": "id",
                  "prop_type": { "role": "dimension", "label": "Property Type" },
                  "ret_pct": { "role": "measure", "label": "Return", "unit": "%", "format": "percent", "defaultAgg": "avg", "polarity": "higherBetter" },
                  "ret_band": "dimension",
                  "email": "personal"
                },
                "order": { "ret_band": ["Down", "Up"] },
                "subject": { "field": "symbol", "label": "Symbol" }
              }
            }
            """;
        var okIssues = Workflow(valid);
        Assert.DoesNotContain(okIssues, i => i.Severity == IssueSeverity.Error);
        Assert.DoesNotContain(okIssues, i => i.Severity == IssueSeverity.Warning);

        // The version itself is the only one the validator takes.
        HasError(Workflow(valid.Replace("\"schemaVersion\": 10", "\"schemaVersion\": 9")), "schemaVersion", "must be 10");

        // Personal field cannot be referenced by derive fromAttr or expr, and derive validates bad expr / missing source.
        var badDerive = Workflow("""
            {
              "schemaVersion": 10,
              "id": "wf",
              "parse": { "parser": "csv", "settings": { "columns": ["a", "email"] } },
              "report": { "attributes": ["a", "email"], "reporters": [ { "type": "null" } ] },
              "derive": [
                { "name": "leak1", "fromAttr": "email" },
                { "name": "leak2", "expr": "email + 1" },
                { "name": "bad_expr", "expr": "a + * 2" },
                { "name": "no_src" }
              ],
              "dataset": { "fields": { "email": "personal", "a": "measure" } }
            }
            """);
        HasError(badDerive, "derive[0].fromAttr", "personal");
        HasError(badDerive, "derive[1].expr", "personal");
        HasError(badDerive, "derive[2].expr");
        HasError(badDerive, "derive[3]", "exactly one source");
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
