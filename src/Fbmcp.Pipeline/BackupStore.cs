// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Fbmcp.Pipeline;

/// <summary>What the backup folder holds, as the agent reports it to fbmcp-c (docs/features/cycles-and-backups.md).</summary>
public sealed record BackupUsage(int Archives, long Bytes);

/// <summary>Measures and prunes the backup folder: <c>&lt;dir&gt;/&lt;yyyy-MM-dd&gt;/&lt;cycleId&gt;/</c> and <c>&lt;dir&gt;/failed/&lt;yyyy-MM-dd&gt;/...</c>.</summary>
public static class BackupStore
{
    /// <summary>The files in the backup folder and their total size. A missing folder is empty. Unfinished <c>.partial</c> copies do not count.</summary>
    public static BackupUsage Measure(string dir)
    {
        if (!Directory.Exists(dir)) return new BackupUsage(0, 0);
        int count = 0;
        long bytes = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string file in Directory.EnumerateFiles(dir, "*", options))
        {
            if (file.EndsWith(".partial", StringComparison.Ordinal)) continue;
            try
            {
                bytes += new FileInfo(file).Length;
                count++;
            }
            catch (IOException)
            {
                // Gone since it was listed.
            }
        }
        return new BackupUsage(count, bytes);
    }

    /// <summary>
    /// Deletes the day folders older than <paramref name="retentionDays"/> (UTC days) from the backup folder and from
    /// its <c>failed</c> folder. Only folders named like a date are touched, never anything else in the folder, and
    /// never today's. Returns the folders it removed. Null or less than 1: keep everything.
    /// </summary>
    public static IReadOnlyList<string> Prune(string dir, int? retentionDays, DateTimeOffset now)
    {
        if (retentionDays is not { } days || days < 1 || !Directory.Exists(dir)) return [];
        DateOnly oldest = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-days);
        var removed = new List<string>();
        foreach (string parent in new[] { dir, Path.Combine(dir, "failed") })
        {
            if (!Directory.Exists(parent)) continue;
            foreach (string folder in Directory.EnumerateDirectories(parent))
            {
                if (!DateOnly.TryParseExact(Path.GetFileName(folder), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day)
                    || day >= oldest
                    || new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }
                try
                {
                    Directory.Delete(folder, recursive: true);
                    removed.Add(folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use or not allowed: the next cycle tries again.
                }
            }
        }
        return removed;
    }
}
