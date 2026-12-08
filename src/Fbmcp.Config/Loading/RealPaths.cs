// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Config.Loading;

/// <summary>Paths with symbolic links followed, so a link cannot lead out of an allowed folder.</summary>
public static class RealPaths
{
    /// <summary>The comparison for paths on this system: case is ignored on Windows and macOS.</summary>
    public static StringComparison Comparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The absolute path <paramref name="full"/> with every symbolic link on the way followed. Parts that do not exist yet are kept.</summary>
    public static string Of(string full)
    {
        string? root = Path.GetPathRoot(full);
        if (root is null)
        {
            return full;
        }
        string current = root;
        foreach (string part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                current = target.FullName;
            }
        }
        return current;
    }

    /// <summary>True when <paramref name="full"/> is <paramref name="root"/> or inside it, links followed on both.</summary>
    public static bool IsUnder(string full, string root)
    {
        string f = Path.TrimEndingDirectorySeparator(Of(Path.GetFullPath(full)));
        string r = Path.TrimEndingDirectorySeparator(Of(Path.GetFullPath(root)));
        return f.Equals(r, Comparison)
            || f.StartsWith(Path.EndsInDirectorySeparator(r) ? r : r + Path.DirectorySeparatorChar, Comparison);
    }
}
