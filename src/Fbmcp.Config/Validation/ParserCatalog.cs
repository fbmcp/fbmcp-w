// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Config.Validation;

/// <summary>
/// The setting keys each built-in fbmp parser reads (fbmp src/parsers/*.cc). fbmp ignores
/// unknown keys silently, so fbmcp-w warns about them. Plugin parsers are not checked.
/// </summary>
public static class ParserCatalog
{
    /// <summary>How a parser reads its timestamps (fbmp docs/features/parsers.md, Timestamps).</summary>
    public static IReadOnlyList<string> TimeKeys { get; } = ["time_format", "date_order", "time_zone"];

    /// <summary>The date orders fbmp accepts for "date_order".</summary>
    public static IReadOnlySet<string> DateOrders { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "auto", "dmy", "mdy", "ymd",
    };

    /// <summary>The csv settings fbmcp-w sets itself for extract.kind xlsx.</summary>
    public static IReadOnlyList<string> XlsxFixedKeys { get; } = ["delimiter", "quote", "header", "quoted_newlines"];

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Keys { get; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["lines"] = [],
            ["pattern"] = ["pattern", "multiline", .. TimeKeys],
            ["jsonl"] = ["time_keys", .. TimeKeys],
            ["logfmt"] = ["time_keys", .. TimeKeys],
            ["syslog"] = ["year"],
            ["csv"] = ["delimiter", "quote", "header", "quoted_newlines", "columns", "time_keys", .. TimeKeys],
            ["xml"] = ["record_path", "inherit", "max_depth", "time_keys", .. TimeKeys],
        };

    /// <summary>Keys whose value fbmp reads as a boolean.</summary>
    public static IReadOnlySet<string> BooleanKeys { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "multiline", "header", "quoted_newlines",
    };

    public static IReadOnlySet<string> BooleanValues { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "true", "false", "1", "0", "yes", "no", "on", "off",
    };

    public static bool IsBuiltIn(string parser) => Keys.ContainsKey(parser);
}
