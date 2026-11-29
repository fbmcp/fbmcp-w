// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text.Json.Serialization;
using Fbmcp.Config.Json;

namespace Fbmcp.Config.Model;

/// <summary>
/// One fbmp filter. Exactly one operator per node:
/// <c>all</c>, <c>none</c>, <c>timeRange</c>, <c>contains</c>, <c>equals</c>, <c>prefix</c>,
/// <c>exists</c>, <c>regex</c>, <c>and</c>, <c>or</c>, <c>not</c>.
/// Text operators test the raw record, or the attribute named in <c>attribute</c>.
/// </summary>
/// <example>{ "and": [ { "attribute": "level", "equals": "ERROR" }, { "contains": "timeout", "caseInsensitive": true } ] }</example>
public sealed record FilterNode
{
    [Description("true: keep every record.")]
    public bool? All { get; set; }

    [Description("true: keep no record.")]
    public bool? None { get; set; }

    [Description("Records with a time in [from, to). ISO 8601 strings or nanoseconds since 1970.")]
    public TimeRangeConfig? TimeRange { get; set; }

    public string? Contains { get; set; }

    [JsonPropertyName("equals")]
    public string? EqualTo { get; set; }

    public string? Prefix { get; set; }

    [Description("true: the attribute exists. Needs attribute.")]
    public bool? Exists { get; set; }

    [Description("A PCRE2 regular expression.")]
    public string? Regex { get; set; }

    public IReadOnlyList<FilterNode>? And { get; set; }

    public IReadOnlyList<FilterNode>? Or { get; set; }

    public FilterNode? Not { get; set; }

    [Description("For contains, equals, prefix, exists, regex: the attribute to test. Left out: the raw record.")]
    public string? Attribute { get; set; }

    [Description("For contains, equals, prefix, regex.")]
    public bool CaseInsensitive { get; set; }

    /// <summary>The names of the operators set on this node.</summary>
    public IReadOnlyList<string> Operators()
    {
        var ops = new List<string>();
        if (All is not null) ops.Add("all");
        if (None is not null) ops.Add("none");
        if (TimeRange is not null) ops.Add("timeRange");
        if (Contains is not null) ops.Add("contains");
        if (EqualTo is not null) ops.Add("equals");
        if (Prefix is not null) ops.Add("prefix");
        if (Exists is not null) ops.Add("exists");
        if (Regex is not null) ops.Add("regex");
        if (And is not null) ops.Add("and");
        if (Or is not null) ops.Add("or");
        if (Not is not null) ops.Add("not");
        return ops;
    }
}

public sealed record TimeRangeConfig
{
    [JsonConverter(typeof(TimestampNsConverter))]
    public long From { get; set; } = long.MinValue;

    [JsonConverter(typeof(TimestampNsConverter))]
    public long To { get; set; } = long.MaxValue;
}
