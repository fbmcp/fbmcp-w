// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Config.Validation;

/// <summary>
/// The setting keys each built-in fbmp parser reads (fbmp src/parsers/*.cc). fbmp ignores
/// unknown keys silently, so fbmcp-w warns about them. Plugin parsers are not checked.
/// </summary>
public static class ParserCatalog
{
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Keys { get; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["lines"] = [],
            ["pattern"] = ["pattern", "multiline"],
            ["jsonl"] = ["time_keys"],
            ["logfmt"] = ["time_keys"],
            ["syslog"] = ["year"],
            ["csv"] = ["delimiter", "quote", "header", "quoted_newlines", "columns", "time_keys"],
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
