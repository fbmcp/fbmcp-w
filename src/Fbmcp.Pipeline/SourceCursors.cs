// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fbmcp.Pipeline;

/// <summary>
/// Where a source run keeps the cursor it reads after next time (docs/features/sources.md). A run claims the source
/// before it reads: the claim carries the stored cursor and, in remote mode, a read lease, so two agents never read
/// the same source at once. A cursor belongs to one source: its fingerprint says which, and a cursor of another
/// fingerprint is never used, so a changed source starts from the beginning instead of skipping records.
/// </summary>
public interface ISourceCursorStore
{
    /// <summary>Claims the source for <paramref name="runId"/>. Throws <see cref="SourceBusyException"/> when another agent reads it.</summary>
    ISourceClaim Claim(string workflowId, string fingerprint, string runId);
}

/// <summary>A run's hold on its source. Disposing it without <see cref="Save"/> gives the source up.</summary>
public interface ISourceClaim : IDisposable
{
    /// <summary>The cursor to read after, or null: read from the beginning.</summary>
    string? Cursor { get; }

    /// <summary>When <see cref="Cursor"/> was stored; null when there is none.</summary>
    DateTimeOffset? SavedAt { get; }

    /// <summary>
    /// Stores the cursor. Called only after the run's records were all delivered. <paramref name="rows"/>: the rows sent
    /// to fbmcp-c, which must hold them first (null: no check). Returns null when stored, else why not.
    /// </summary>
    string? Save(string cursor, long? rows);
}

/// <summary>Another agent reads the source now.</summary>
public sealed class SourceBusyException : Exception
{
    public SourceBusyException()
    {
    }

    public SourceBusyException(string message) : base(message)
    {
    }

    public SourceBusyException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>A scheduled read came too early: the source was read less than its interval ago, for example before a restart.</summary>
public sealed class SourceNotDueException(DateTimeOffset due) : Exception($"the source is due at {due:O}")
{
    public DateTimeOffset Due { get; } = due;
}

/// <summary>The cursor in a file: <c>&lt;workDir&gt;/cursors/&lt;workflow&gt;.json</c>, replaced atomically. For instances without fbmcp-c.</summary>
public sealed class LocalCursorStore(string workDir) : ISourceCursorStore
{
    private readonly string _dir = Path.Combine(Path.GetFullPath(workDir), "cursors");

    public ISourceClaim Claim(string workflowId, string fingerprint, string runId) =>
        new LocalClaim(this, workflowId, fingerprint, runId, Read(workflowId, fingerprint));

    /// <summary>The stored cursor, or null when there is none for this fingerprint.</summary>
    public string? Load(string workflowId, string fingerprint) => Read(workflowId, fingerprint)?.Cursor;

    private CursorFile? Read(string workflowId, string fingerprint)
    {
        string path = PathOf(workflowId);
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            CursorFile? file = JsonSerializer.Deserialize(File.ReadAllText(path), PipelineJsonContext.Default.CursorFile);
            return file is not null && file.Fingerprint == fingerprint ? file : null;
        }
        catch (JsonException)
        {
            return null; // A damaged file: read from the start, like a new source.
        }
    }

    public void Save(string workflowId, string fingerprint, string cursor, string runId)
    {
        Fbmcp.Audit.PrivateDirectory.Create(_dir);
        string path = PathOf(workflowId);
        string temp = path + ".tmp";
        var file = new CursorFile { Fingerprint = fingerprint, Cursor = cursor, RunId = runId, SavedAt = DateTimeOffset.UtcNow };
        File.WriteAllText(temp, JsonSerializer.Serialize(file, PipelineJsonContext.Default.CursorFile) + "\n");
        File.Move(temp, path, overwrite: true);
    }

    private string PathOf(string workflowId) => Path.Combine(_dir, workflowId + ".json");

    private sealed class LocalClaim(LocalCursorStore store, string workflowId, string fingerprint, string runId, CursorFile? stored) : ISourceClaim
    {
        public string? Cursor { get; } = stored?.Cursor;

        public DateTimeOffset? SavedAt { get; } = stored?.SavedAt;

        public string? Save(string cursor, long? rows)
        {
            try
            {
                store.Save(workflowId, fingerprint, cursor, runId);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ex.Message;
            }
        }

        public void Dispose()
        {
        }
    }
}

/// <summary>One stored cursor.</summary>
public sealed record CursorFile
{
    public string Fingerprint { get; init; } = "";
    public string Cursor { get; init; } = "";
    public string RunId { get; init; } = "";
    public DateTimeOffset SavedAt { get; init; }
}

/// <summary>The identity of a source for its cursor: what it reads and what the cursor counts by. Never a secret.</summary>
internal static class SourceFingerprint
{
    public static string Of(params string?[] parts)
    {
        string joined = string.Join("\n", parts.Select(p => p ?? ""));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(joined)));
    }
}
