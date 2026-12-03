// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Config.Store;

namespace Fbmcp.Pipeline;

/// <summary>
/// Locks a run's output files (docs/features/bridge.md): several workflows, in the CLI and the service,
/// may write to the same report file, and must not write it at the same time. Each output gets a
/// <c>&lt;file&gt;.lock</c> next to it, taken in a fixed order so two runs never wait on each other.
/// </summary>
internal sealed class OutputLocks : IDisposable
{
    private readonly List<FileStream> _held = [];

    private OutputLocks()
    {
    }

    /// <summary>How long a run waits for another run to finish writing a shared output.</summary>
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromHours(1);

    public static OutputLocks Acquire(IEnumerable<string?> fbmdrConfigs)
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string? config in fbmdrConfigs)
        {
            if (config is null || JsonNode.Parse(config)?["reporters"] is not JsonArray reporters) continue;
            foreach (JsonObject reporter in reporters.OfType<JsonObject>())
            {
                foreach (string key in new[] { "path", "dead_letter_path" })
                {
                    if (reporter[key] is JsonValue v && v.TryGetValue(out string? p) && Path.IsPathFullyQualified(p))
                    {
                        files.Add(p);
                    }
                }
            }
        }
        var locks = new OutputLocks();
        try
        {
            foreach (string file in files)
            {
                locks._held.Add(FileLock.Acquire(file + ".lock", Timeout));
            }
            return locks;
        }
        catch
        {
            locks.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (FileStream f in _held)
        {
            f.Dispose();
        }
        _held.Clear();
    }
}
