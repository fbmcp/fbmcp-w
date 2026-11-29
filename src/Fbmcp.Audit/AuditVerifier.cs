// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Audit;

/// <summary>Where the trail is broken. <see cref="Line"/> is 1-based; 0 means the file as a whole.</summary>
public sealed record AuditProblem(string File, int Line, long? Seq, string Message)
{
    public override string ToString() => Line > 0 ? $"{File}:{Line} (seq {Seq}): {Message}" : $"{File}: {Message}";
}

public sealed record AuditVerification
{
    public int Files { get; init; }
    public long Entries { get; init; }
    public long LastSeq { get; init; }
    public string? LastHash { get; init; }

    /// <summary>True if signatures were checked (a key was given).</summary>
    public bool SignaturesChecked { get; init; }

    /// <summary>Entries written without a signature (audit.allowUnsigned).</summary>
    public long UnsignedEntries { get; init; }

    public long RunFilesChecked { get; init; }

    /// <summary>The first problem found. Verification stops there, because later entries chain to it.</summary>
    public AuditProblem? Problem { get; init; }

    public IReadOnlyList<string> Notes { get; init; } = [];

    public bool Ok => Problem is null;
}

/// <summary>Checks the whole trail: each entry's hash, the chain, the signatures, head.json and the run files.</summary>
public static class AuditVerifier
{
    public const string RunFilesType = "run.files";

    public static AuditVerification Verify(string directory, byte[]? key)
    {
        string dir = Path.GetFullPath(directory);
        var notes = new List<string>();
        IReadOnlyList<string> files = AuditTrail.DayFiles(dir);
        long expectedSeq = 1;
        string prevHash = AuditEntry.Genesis;
        long entries = 0, unsigned = 0, runFiles = 0;
        key = key is { Length: > 0 } ? key : null;
        AuditProblem? problem = null;

        AuditVerification Result() => new()
        {
            Files = files.Count,
            Entries = entries,
            LastSeq = expectedSeq - 1,
            LastHash = expectedSeq > 1 ? prevHash : null,
            SignaturesChecked = key is not null,
            UnsignedEntries = unsigned,
            RunFilesChecked = runFiles,
            Problem = problem,
            Notes = notes,
        };

        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            string[] lines = File.ReadAllLines(file);
            if (lines.Length == 0)
            {
                problem = new AuditProblem(name, 0, null, "the file is empty");
                return Result();
            }
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                AuditEntry entry;
                string hash;
                byte[] canonical;
                try
                {
                    entry = AuditEntry.Parse(line);
                    (hash, canonical) = AuditEntry.HashOfLine(line);
                }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
                {
                    problem = new AuditProblem(name, i + 1, null, $"not an audit entry: {ex.Message}");
                    return Result();
                }

                string? why =
                    entry.Seq != expectedSeq ? $"seq is {entry.Seq}, expected {expectedSeq}: an entry is missing or out of order"
                    : entry.PrevHash != prevHash ? "prevHash does not match the entry before: an entry was removed, added or reordered"
                    : entry.Hash != hash ? "the hash does not match the content: the entry was changed"
                    : AuditTrail.DayFileName(entry.Time) != name ? $"the entry's day ({entry.Time:yyyy-MM-dd}) does not match its file"
                    : null;
                if (why is null && key is not null)
                {
                    if (entry.Mac is null)
                    {
                        unsigned++;
                    }
                    else if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(entry.Mac), HMACSHA256.HashData(key, canonical)))
                    {
                        why = "the signature does not match: the entry was changed or written without the key";
                    }
                }
                else if (why is null && entry.Mac is null)
                {
                    unsigned++;
                }
                if (why is null && entry.Type == RunFilesType)
                {
                    why = CheckRunFile(dir, entry.Data);
                    runFiles++;
                }
                if (why is not null)
                {
                    problem = new AuditProblem(name, i + 1, entry.Seq, why);
                    return Result();
                }
                prevHash = entry.Hash;
                expectedSeq++;
                entries++;
            }
        }

        AuditTrail.Head? head = AuditTrail.ReadHead(dir, out string? headError);
        if (headError is not null)
        {
            problem = new AuditProblem(AuditTrail.HeadFile, 0, null, headError);
        }
        else if (head is null)
        {
            if (entries > 0) problem = new AuditProblem(AuditTrail.HeadFile, 0, null, "is missing");
        }
        else if (head.Seq != expectedSeq - 1 || head.Hash != prevHash)
        {
            problem = new AuditProblem(AuditTrail.HeadFile, 0, head.Seq,
                head.Seq > expectedSeq - 1
                    ? $"says the trail ends at seq {head.Seq}, but it ends at {expectedSeq - 1}: entries were removed from the end"
                    : $"says the trail ends at seq {head.Seq}, but it ends at {expectedSeq - 1}");
        }
        else if (key is not null && head.Mac is not null && !AuditTrail.HeadMacOk(head, key))
        {
            problem = new AuditProblem(AuditTrail.HeadFile, 0, head.Seq, "the signature does not match");
        }

        if (key is null) notes.Add("signatures not checked: no key given");
        if (unsigned > 0) notes.Add($"{unsigned} entr{(unsigned == 1 ? "y is" : "ies are")} not signed (audit.allowUnsigned)");
        return Result();
    }

    private static string? CheckRunFile(string dir, JsonObject data)
    {
        string? relative = data["file"]?.GetValue<string>();
        string? expected = data["sha256"]?.GetValue<string>();
        long? lines = data["lines"]?.GetValue<long>();
        if (relative is null || expected is null)
        {
            return "a run.files entry needs file and sha256";
        }
        string path = Path.GetFullPath(Path.Combine(dir, relative));
        if (!path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return $"run file '{relative}' is outside the audit folder";
        }
        if (!File.Exists(path))
        {
            return $"run file '{relative}' is missing";
        }
        using FileStream fs = File.OpenRead(path);
        if (Convert.ToHexStringLower(SHA256.HashData(fs)) != expected)
        {
            return $"run file '{relative}' was changed: its hash does not match";
        }
        if (lines is not null && File.ReadLines(path).LongCount() != lines)
        {
            return $"run file '{relative}' has a different number of lines";
        }
        return null;
    }

    /// <summary>
    /// Everything the trail holds about one run: its entries and its per-file results,
    /// plus whether the whole trail verifies.
    /// </summary>
    public static JsonObject Export(string directory, string runId, byte[]? key)
    {
        string dir = Path.GetFullPath(directory);
        AuditVerification verification = Verify(dir, key);
        var entries = new JsonArray();
        var files = new JsonArray();
        foreach (string file in AuditTrail.DayFiles(dir))
        {
            foreach (string line in File.ReadLines(file))
            {
                AuditEntry e;
                try
                {
                    e = AuditEntry.Parse(line);
                }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
                {
                    continue; // Reported by the verification.
                }
                if (e.RunId != runId) continue;
                entries.Add(JsonNode.Parse(line));
                if (e.Type == RunFilesType && e.Data["file"]?.GetValue<string>() is { } relative)
                {
                    string path = Path.GetFullPath(Path.Combine(dir, relative));
                    if (path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(path))
                    {
                        foreach (string fileLine in File.ReadLines(path))
                        {
                            files.Add(JsonNode.Parse(fileLine));
                        }
                    }
                }
            }
        }
        return new JsonObject
        {
            ["runId"] = runId,
            ["trailVerified"] = verification.Ok,
            ["signaturesChecked"] = verification.SignaturesChecked,
            ["problem"] = verification.Problem?.ToString(),
            ["entries"] = entries,
            ["files"] = files,
        };
    }
}
