// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fbmcp.Config.Json;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Config.Store;

/// <summary>Where a revision came from.</summary>
public static class RevisionOrigins
{
    /// <summary>The local file changed (by hand or by a tool).</summary>
    public const string Local = "local";

    /// <summary>Pulled from the remote API.</summary>
    public const string Remote = "remote";

    /// <summary>A local change that a remote change replaced in a sync conflict (Q2).</summary>
    public const string LocalOverridden = "local-overridden";
}

/// <summary>One saved revision of a workflow.</summary>
public sealed record WorkflowRevision
{
    public long Revision { get; set; }
    public string Hash { get; set; } = "";
    public string Origin { get; set; } = "";
    public string Actor { get; set; } = "";
    public DateTimeOffset SavedAt { get; set; }

    /// <summary>The full workflow config, defaults included, references left in place.</summary>
    public JsonObject Config { get; set; } = [];
}

/// <summary>
/// The workflow files (<c>&lt;dir&gt;/&lt;id&gt;.json</c>) and their history
/// (<c>&lt;dir&gt;/history/&lt;id&gt;/&lt;revision&gt;.json</c>). The history is authoritative for
/// revision numbers; the file's own <c>revision</c> is only updated when fbmcp-w writes the file.
/// </summary>
public sealed partial class WorkflowStore
{
    private const string HistoryFolder = "history";

    public WorkflowStore(string workflowsDir)
    {
        Directory = Path.GetFullPath(workflowsDir);
    }

    public string Directory { get; }

    /// <summary>Raised after a new revision is recorded, with the revision before it (null for the first).</summary>
    public event Action<WorkflowRevision, WorkflowRevision?>? Recorded;

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    public static partial Regex IdPattern();

    /// <summary>The ids of all workflow files, sorted.</summary>
    public IReadOnlyList<string> ListIds()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return [];
        }
        return System.IO.Directory.EnumerateFiles(Directory, "*.json", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    public string PathOf(string id)
    {
        if (!IdPattern().IsMatch(id))
        {
            throw new ArgumentException($"'{id}' is not a valid workflow id (lower-case letters, digits, '-' and '_', at most 64).", nameof(id));
        }
        return Path.Combine(Directory, id + ".json");
    }

    public LoadedConfig<WorkflowConfig> Load(string id, LoadOptions? options = null) =>
        ConfigLoader.LoadWorkflow(PathOf(id), options);

    /// <summary>All saved revisions, oldest first.</summary>
    public IReadOnlyList<WorkflowRevision> History(string id)
    {
        string dir = HistoryDir(id);
        if (!System.IO.Directory.Exists(dir))
        {
            return [];
        }
        return System.IO.Directory.EnumerateFiles(dir, "*.json")
            .Select(ReadRevision)
            .OrderBy(r => r.Revision)
            .ToList();
    }

    public WorkflowRevision? Latest(string id)
    {
        IReadOnlyList<WorkflowRevision> history = History(id);
        return history.Count == 0 ? null : history[^1];
    }

    public WorkflowRevision? Get(string id, long revision)
    {
        string file = RevisionFile(id, revision);
        return File.Exists(file) ? ReadRevision(file) : null;
    }

    /// <summary>
    /// Records the workflow file as it is now (without env or <c>--set</c> overrides). If its
    /// hash equals the latest revision's, that revision is returned and nothing is written.
    /// </summary>
    public WorkflowRevision Snapshot(string id, string origin, string actor)
    {
        LoadedConfig<WorkflowConfig> loaded = Load(id);
        if (loaded.Config is null)
        {
            throw new InvalidOperationException(
                $"Workflow '{id}' cannot be read: {string.Join("; ", loaded.Issues)}");
        }
        return Record(id, loaded.Config, loaded.Hash!, origin, actor);
    }

    /// <summary>
    /// Writes the workflow file and records it as a new revision. Used when a config arrives
    /// from somewhere else (the remote API). Nothing is written if the content did not change.
    /// </summary>
    public WorkflowRevision Save(WorkflowConfig config, string origin, string actor)
    {
        ArgumentNullException.ThrowIfNull(config);
        using FileStream _ = Lock();
        var model = (JsonObject)JsonSerializer.SerializeToNode(config, ConfigJson.Context.WorkflowConfig)!;
        string hash = CanonicalJson.Hash(model);
        WorkflowRevision? latest = Latest(config.Id);
        if (latest?.Hash == hash && File.Exists(PathOf(config.Id)))
        {
            return latest;
        }
        long next = NextRevision(latest, config.Revision);
        WorkflowConfig stamped = config with { Revision = next };
        WriteAtomic(PathOf(config.Id), JsonSerializer.Serialize(stamped, ConfigJson.Context.WorkflowConfig));
        return RecordLocked(config.Id, stamped, hash, origin, actor);
    }

    private WorkflowRevision Record(string id, WorkflowConfig config, string hash, string origin, string actor)
    {
        using FileStream _ = Lock();
        return RecordLocked(id, config, hash, origin, actor);
    }

    /// <summary>Records a revision; the caller holds the lock.</summary>
    private WorkflowRevision RecordLocked(string id, WorkflowConfig config, string hash, string origin, string actor)
    {
        WorkflowRevision? latest = Latest(id);
        if (latest?.Hash == hash)
        {
            return latest;
        }
        long next = NextRevision(latest, config.Revision);
        var model = (JsonObject)JsonSerializer.SerializeToNode(config with { Revision = next }, ConfigJson.Context.WorkflowConfig)!;
        var revision = new WorkflowRevision
        {
            Revision = next,
            Hash = hash,
            Origin = origin,
            Actor = actor,
            SavedAt = DateTimeOffset.UtcNow,
            Config = model,
        };
        System.IO.Directory.CreateDirectory(HistoryDir(id));
        string file = RevisionFile(id, next);
        if (File.Exists(file))
        {
            throw new InvalidOperationException($"Revision {next} of '{id}' already exists in the history.");
        }
        WriteAtomic(file, JsonSerializer.Serialize(revision, ConfigJson.Context.WorkflowRevision));
        Recorded?.Invoke(revision, latest);
        return revision;
    }

    /// <summary>The store's lock: several processes may record at once (run, serve, sync).</summary>
    private FileStream Lock() => FileLock.Acquire(Path.Combine(Directory, HistoryFolder, ".lock"), TimeSpan.FromSeconds(30));

    private static long NextRevision(WorkflowRevision? latest, long fileRevision) =>
        Math.Max((latest?.Revision ?? 0) + 1, fileRevision);

    private string HistoryDir(string id)
    {
        _ = PathOf(id); // Validates the id before it becomes part of a path.
        return Path.Combine(Directory, HistoryFolder, id);
    }

    private string RevisionFile(string id, long revision) =>
        Path.Combine(HistoryDir(id), revision.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + ".json");

    private static WorkflowRevision ReadRevision(string file) =>
        JsonSerializer.Deserialize(File.ReadAllText(file), ConfigJson.Context.WorkflowRevision)
        ?? throw new InvalidDataException($"'{file}' is empty.");

    /// <summary>Writes through a temporary file in the same folder, so readers never see half a file.</summary>
    internal static void WriteAtomic(string path, string content)
    {
        string dir = Path.GetDirectoryName(path)!;
        System.IO.Directory.CreateDirectory(dir);
        string temp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temp, content + "\n");
        File.Move(temp, path, overwrite: true);
    }
}
