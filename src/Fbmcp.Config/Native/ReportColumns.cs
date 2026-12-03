// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Config.Model;

namespace Fbmcp.Config.Native;

/// <summary>
/// The columns fbmcp-w puts on every report row (docs/features/bridge.md, docs/features/summaries.md), and the fbmdr
/// configs that carry them. The bridge writes the values; this class names where they are.
/// </summary>
public static class ReportColumns
{
    /// <summary>One standard column: its name, its JSONPath in the bridge's record, its fbmdr type.</summary>
    public sealed record Column(string Name, string Path, string Type);

    /// <summary>The run's columns, on detail and summary rows alike.</summary>
    public static IReadOnlyList<Column> Run { get; } =
    [
        new("instance", "$.run.instance", "string"),
        new("cycle_id", "$.run.cycle_id", "string"),
        new("backup_dir", "$.run.backup_dir", "string"),
        new("workflow", "$.run.workflow", "string"),
        new("workflow_revision", "$.run.revision", "int64"),
        new("config_hash", "$.run.config_hash", "string"),
        new("run_id", "$.run.id", "string"),
    ];

    /// <summary>Every detail row starts with these, in this order.</summary>
    public static IReadOnlyList<Column> Standard { get; } =
    [
        .. Run,
        new("terminal", "$.source.terminal", "string"),
        new("archive", "$.source.archive", "string"),
        new("file", "$.source.path", "string"),
        new("line", "$.line", "int64"),
        new("raw", "$.raw", "string"),

        // The event's details (10.3).
        new("event_ts", "$.ts", "int64"),
        new("event_date", "$.date", "string"),
        new("event_time", "$.time", "string"),
        new("inner_archive", "$.source.inner", "string"),
    ];

    /// <summary>The group keys a summary may use besides <c>attrs.&lt;key&gt;</c>.</summary>
    public static IReadOnlyList<string> GroupKeys { get; } = ["terminal", "archive", "file", "day"];

    /// <summary>The summary's own value columns, after the group columns.</summary>
    public static IReadOnlyList<string> SummaryValues { get; } = ["matched", "first_ts", "last_ts"];

    /// <summary>The column name of a group key: <c>attrs.level</c> becomes <c>level</c>.</summary>
    public static string GroupColumn(string key) =>
        key.StartsWith("attrs.", StringComparison.Ordinal) ? key["attrs.".Length..] : key;

    /// <summary>The attribute names a workflow lists in <c>report.attributes</c>, in order; non-strings are skipped.</summary>
    public static IReadOnlyList<string> Attributes(JsonObject report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report["attributes"] is JsonArray list
            ? [.. list.OfType<JsonValue>().Where(v => v.GetValueKind() == JsonValueKind.String).Select(v => v.GetValue<string>())]
            : [];
    }

    /// <summary>
    /// The fbmdr fields of a detail row: the standard columns, then one text column per listed
    /// attribute, named like the attribute.
    /// </summary>
    public static JsonArray Fields(IEnumerable<string> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        var result = new JsonArray(Standard.Select(c => (JsonNode?)Field(c.Name, c.Path, c.Type)).ToArray());
        foreach (string name in attributes)
        {
            result.Add((JsonNode)Field(name, $"$.attrs['{name}']", "string"));
        }
        return result;
    }

    /// <summary>
    /// The fbmdr config text of a workflow's summary, or null when it has no reporters. The
    /// summary record is <c>{"run":{…},"group":{"g0":…},"matched":n,"first_ts":ns,"last_ts":ns}</c>;
    /// groups are numbered so any attribute name works as a column.
    /// </summary>
    public static string? SummaryFbmdrConfig(WorkflowConfig workflow, Func<string, string>? resolvePath = null)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        if (workflow.Summary.Reporters.Count == 0)
        {
            return null;
        }
        var fields = new JsonArray(Run.Select(c => (JsonNode?)Field(c.Name, c.Path, c.Type)).ToArray());
        for (int i = 0; i < workflow.Summary.GroupBy.Count; i++)
        {
            fields.Add((JsonNode)Field(GroupColumn(workflow.Summary.GroupBy[i]), $"$.group.g{i}", "string"));
        }
        fields.Add((JsonNode)Field("matched", "$.matched", "int64"));
        fields.Add((JsonNode)TimeField("first_ts", "$.first_ts"));
        fields.Add((JsonNode)TimeField("last_ts", "$.last_ts"));
        var report = new JsonObject
        {
            ["input"] = new JsonObject { ["fields"] = fields },
            ["reporters"] = workflow.Summary.Reporters.DeepClone(),
        };
        if (workflow.Report["runtime"] is JsonObject runtime)
        {
            report["runtime"] = runtime.DeepClone();
        }
        return NativeMapping.ToFbmdrConfig(report, resolvePath, standardColumns: false);
    }

    /// <summary>
    /// The fbmdr config text of a workflow's categories, or null when it has no reporters. The category
    /// record is <c>{"run":{…},"name":…,"value":…,"day":…,"matched":n,"first_ts":ns,"last_ts":ns}</c>.
    /// </summary>
    public static string? CategoriesFbmdrConfig(WorkflowConfig workflow, Func<string, string>? resolvePath = null)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        if (workflow.Categories.Reporters.Count == 0)
        {
            return null;
        }
        var fields = new JsonArray(Run.Select(c => (JsonNode?)Field(c.Name, c.Path, c.Type)).ToArray());
        fields.Add((JsonNode)Field("name", "$.name", "string"));
        fields.Add((JsonNode)Field("value", "$.value", "string"));
        fields.Add((JsonNode)Field("day", "$.day", "string"));
        fields.Add((JsonNode)Field("matched", "$.matched", "int64"));
        fields.Add((JsonNode)TimeField("first_ts", "$.first_ts"));
        fields.Add((JsonNode)TimeField("last_ts", "$.last_ts"));
        var report = new JsonObject
        {
            ["input"] = new JsonObject { ["fields"] = fields },
            ["reporters"] = workflow.Categories.Reporters.DeepClone(),
        };
        if (workflow.Report["runtime"] is JsonObject runtime)
        {
            report["runtime"] = runtime.DeepClone();
        }
        return NativeMapping.ToFbmdrConfig(report, resolvePath, standardColumns: false);
    }

    private static JsonObject Field(string name, string path, string type) =>
        new() { ["name"] = name, ["path"] = path, ["type"] = type };

    private static JsonObject TimeField(string name, string path) =>
        new() { ["name"] = name, ["path"] = path, ["type"] = "timestamp", ["format"] = "epoch_ns" };
}
