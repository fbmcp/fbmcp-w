// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Config.Store;

/// <summary>
/// Marks the folders an instance owns with its id, so two instances on one
/// machine never share a work, audit, backup or input folder. The CLI and the service of the same
/// instance share them freely: the marker names an instance, not a process.
/// </summary>
public static class InstanceFolders
{
    public const string MarkerFile = ".fbmcp-instance";

    /// <summary>
    /// Claims every folder of the instance: creates the work, audit and backup folders, and writes
    /// the marker where there is none. Returns the problems; empty means the folders are this instance's.
    /// </summary>
    public static IReadOnlyList<string> Claim(LoadedConfig<InstanceConfig> instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        InstanceConfig r = instance.Resolved ?? throw new ArgumentException("The instance config has errors.", nameof(instance));
        string id = r.InstanceId ?? throw new ArgumentException("instanceId is required.", nameof(instance));
        var problems = new List<string>();
        var folders = new List<(string Key, string Path, bool Create)>
        {
            ("runtime.workDir", instance.ResolvePath(r.Runtime.WorkDir), true),
            ("audit.dir", instance.ResolvePath(r.Audit.Dir), true),
            ("backup.dir", instance.ResolvePath(r.Backup.Dir), true),
        };
        if (r.Cycle.InputDir is { Length: > 0 } input)
        {
            folders.Add(("cycle.inputDir", instance.ResolvePath(input), false));
        }
        foreach (var (key, path, create) in folders)
        {
            if (Claim(path, id, create) is { } problem)
            {
                problems.Add($"{key}: {problem}");
            }
        }
        return problems;
    }

    /// <summary>Claims one folder. Returns why it belongs to someone else, or null.</summary>
    public static string? Claim(string folder, string instanceId, bool create)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        if (!Directory.Exists(folder))
        {
            if (!create) return null;
            Directory.CreateDirectory(folder);
        }
        string marker = Path.Combine(folder, MarkerFile);
        using (FileLock.Acquire(marker + ".lock", TimeSpan.FromSeconds(30)))
        {
            if (File.Exists(marker))
            {
                // nosemgrep: csharp.lang.security.filesystem.unsafe-path-combine.unsafe-path-combine -- a fixed name in a folder of the instance's own settings
                string owner = File.ReadAllText(marker).Trim();
                return owner == instanceId ? null
                    : $"'{folder}' belongs to instance '{owner}'; every instance needs its own folders";
            }
            // nosemgrep: csharp.lang.security.filesystem.unsafe-path-combine.unsafe-path-combine -- a fixed name in a folder of the instance's own settings
            File.WriteAllText(marker, instanceId + "\n");
        }
        return null;
    }
}
