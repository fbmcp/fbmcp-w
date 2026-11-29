// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Config.Validation;

public enum IssueSeverity
{
    Warning,
    Error,
}

/// <summary>One problem in a config. <see cref="Path"/> is the dotted key path, for example <c>extract.kind</c>.</summary>
public sealed record ConfigIssue(IssueSeverity Severity, string Source, string Path, string Message)
{
    public static ConfigIssue Error(string source, string path, string message) => new(IssueSeverity.Error, source, path, message);

    public static ConfigIssue Warning(string source, string path, string message) => new(IssueSeverity.Warning, source, path, message);

    public override string ToString()
    {
        string where = Path.Length == 0 ? Source : $"{Source}: {Path}";
        return $"{(Severity == IssueSeverity.Error ? "error" : "warning")}: {where}: {Message}";
    }
}
