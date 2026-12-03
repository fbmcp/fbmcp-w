// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Fbmcp.Pipeline;

/// <summary>
/// Checks a run's archives before anything reads them (docs/features/safety.md): each must exist,
/// be readable, and sit under an allowed root, also after following symbolic links.
/// </summary>
public static class InputGuard
{
    /// <summary>Returns one message per problem; empty when all archives are fine.</summary>
    public static IReadOnlyList<string> Check(IReadOnlyList<string> archives, IReadOnlyList<string> allowedRoots)
    {
        ArgumentNullException.ThrowIfNull(archives);
        ArgumentNullException.ThrowIfNull(allowedRoots);
        var problems = new List<string>();
        if (archives.Count == 0)
        {
            problems.Add("no archives given");
        }
        var roots = allowedRoots.Select(r => WithSeparator(RealPath(Path.GetFullPath(r)))).ToList();
        foreach (string archive in archives)
        {
            string full = Path.GetFullPath(archive);
            if (!File.Exists(full))
            {
                problems.Add($"'{archive}' does not exist or is not a file");
                continue;
            }
            string real = RealPath(full);
            if (roots.Count > 0 && !roots.Any(root => real.StartsWith(root, PathComparison)))
            {
                problems.Add($"'{archive}' is not under an allowed input root");
                continue;
            }
            try
            {
                using FileStream _ = File.OpenRead(full);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"'{archive}' cannot be read: {ex.Message}");
            }
        }
        return problems;
    }

    /// <summary>Lower-case hex SHA-256 of a whole file.</summary>
    public static string Sha256(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Path, long Size, DateTime Written), Lazy<string>> ArchiveHashes = new();

    /// <summary>
    /// <see cref="Sha256"/> of an archive, once per version of the file: the runs of a cycle read the same archives,
    /// and hashing each one per run repeated the same work (docs/performance/avoided-work.md). A changed size or time hashes again.
    /// </summary>
    public static string ArchiveSha256(string path)
    {
        var info = new FileInfo(path);
        var key = (path, info.Length, info.LastWriteTimeUtc);
        if (ArchiveHashes.Count > 4096) ArchiveHashes.Clear();
        return ArchiveHashes.GetOrAdd(key, k => new Lazy<string>(() => Sha256(k.Path))).Value;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string WithSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    /// <summary>The path with every symbolic link on the way followed.</summary>
    internal static string RealPath(string full)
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
}
