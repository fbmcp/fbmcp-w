// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Fbmcp.Audit.Tests;

public sealed class AuditTests : IDisposable
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("test-key-0123456789abcdef0123456789");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fbmcp-audit-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FixedTime _time = new(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp files are harmless.
        }
    }

    private AuditTrail Trail(byte[]? key = null) => new(_dir, key ?? Key, "tester", "host1", _time);

    private string Day => Path.Combine(_dir, "2026-11-29.ndjson");

    private void Write(int count, AuditTrail? trail = null)
    {
        trail ??= Trail();
        for (int i = 0; i < count; i++)
        {
            trail.Append("test.event", new JsonObject { ["i"] = i, ["text"] = $"entry {i}" }, runId: i % 2 == 0 ? "RUN1" : null);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    private AuditVerification Verify(byte[]? key = null) => AuditVerifier.Verify(_dir, key ?? Key);

    [Fact]
    public void Entries_are_chained_numbered_and_signed()
    {
        Write(5);
        string[] lines = File.ReadAllLines(Day);
        var entries = lines.Select(AuditEntry.Parse).ToList();

        Assert.Equal([1L, 2, 3, 4, 5], entries.Select(e => e.Seq));
        Assert.Equal(AuditEntry.Genesis, entries[0].PrevHash);
        for (int i = 1; i < entries.Count; i++)
        {
            Assert.Equal(entries[i - 1].Hash, entries[i].PrevHash);
        }
        Assert.All(entries, e => Assert.NotNull(e.Mac));
        Assert.Equal("tester", entries[0].Actor);
        Assert.Equal("host1", entries[0].Host);

        AuditVerification v = Verify();
        Assert.True(v.Ok, v.Problem?.ToString());
        Assert.Equal(5, v.Entries);
        Assert.True(v.SignaturesChecked);
    }

    [Fact]
    public void An_empty_trail_verifies() => Assert.True(Verify().Ok);

    [Fact]
    public void A_changed_value_is_detected()
    {
        Write(5);
        string[] lines = File.ReadAllLines(Day);
        lines[2] = lines[2].Replace("entry 2", "entry X", StringComparison.Ordinal);
        File.WriteAllLines(Day, lines);

        AuditVerification v = Verify();
        Assert.False(v.Ok);
        Assert.Equal(3, v.Problem!.Line);
        Assert.Contains("hash does not match", v.Problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_change_with_a_recomputed_hash_chain_is_caught_by_the_signature()
    {
        Write(5);
        // An attacker without the key changes entry 3 and rebuilds every hash after it.
        RewriteFrom(2, line => line.Replace("entry 2", "entry X", StringComparison.Ordinal));

        Assert.True(AuditVerifier.Verify(_dir, null).Problem is null or { Line: 0 }, "without the key the chain itself looks fine");
        AuditVerification v = Verify();
        Assert.False(v.Ok);
        Assert.Equal(3, v.Problem!.Line);
        Assert.Contains("signature", v.Problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_removed_entry_is_detected()
    {
        Write(5);
        var lines = File.ReadAllLines(Day).ToList();
        lines.RemoveAt(2);
        File.WriteAllLines(Day, lines);

        AuditVerification v = Verify();
        Assert.False(v.Ok);
        Assert.Equal(3, v.Problem!.Line);
        Assert.Contains("seq is 4, expected 3", v.Problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Swapped_entries_are_detected()
    {
        Write(5);
        string[] lines = File.ReadAllLines(Day);
        (lines[1], lines[2]) = (lines[2], lines[1]);
        File.WriteAllLines(Day, lines);

        Assert.Equal(2, Verify().Problem!.Line);
    }

    [Fact]
    public void Entries_cut_off_the_end_are_detected_by_the_head()
    {
        Write(5);
        File.WriteAllLines(Day, File.ReadAllLines(Day).Take(3));

        AuditVerification v = Verify();
        Assert.False(v.Ok);
        Assert.Equal(AuditTrail.HeadFile, v.Problem!.File);
        Assert.Contains("removed from the end", v.Problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Appending_to_a_cut_trail_fails_instead_of_hiding_it()
    {
        Write(5);
        File.WriteAllLines(Day, File.ReadAllLines(Day).Take(3));

        var ex = Assert.Throws<AuditException>(() => Write(1));
        Assert.Contains("removed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_forged_head_is_detected()
    {
        Write(3);
        string head = Path.Combine(_dir, AuditTrail.HeadFile);
        File.WriteAllText(head, File.ReadAllText(head).Replace("\"seq\":3", "\"seq\":2", StringComparison.Ordinal));

        Assert.False(Verify().Ok);
        Assert.Throws<AuditException>(() => Write(1));
    }

    [Fact]
    public void A_crash_between_the_entry_and_the_head_is_recovered()
    {
        Write(3);
        string head = Path.Combine(_dir, AuditTrail.HeadFile);
        string old = File.ReadAllText(head);
        Write(1);
        File.WriteAllText(head, old); // The head update of entry 4 was lost.

        Write(1);

        AuditVerification v = Verify();
        Assert.True(v.Ok, v.Problem?.ToString());
        Assert.Equal(5, v.LastSeq);
    }

    [Fact]
    public void The_chain_continues_across_days_and_a_deleted_day_is_detected()
    {
        Write(2);
        _time.Advance(TimeSpan.FromDays(1));
        Write(2);
        _time.Advance(TimeSpan.FromDays(1));
        Write(2);

        string[] files = Directory.GetFiles(_dir, "*.ndjson").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(3, files.Length);
        Assert.True(Verify().Ok);
        Assert.Equal(AuditEntry.Parse(File.ReadAllLines(files[0])[^1]).Hash, AuditEntry.Parse(File.ReadAllLines(files[1])[0]).PrevHash);

        File.Delete(files[1]);
        AuditVerification v = Verify();
        Assert.False(v.Ok);
        Assert.Equal(Path.GetFileName(files[2]), v.Problem!.File);
    }

    [Fact]
    public void An_entry_moved_to_another_day_file_is_detected()
    {
        Write(2);
        _time.Advance(TimeSpan.FromDays(1));
        Write(1);
        string[] files = Directory.GetFiles(_dir, "*.ndjson").Order(StringComparer.Ordinal).ToArray();
        // Move the next day's entry into the first file and drop the second file.
        File.AppendAllLines(files[0], File.ReadAllLines(files[1]));
        File.Delete(files[1]);

        Assert.Contains("day", Verify().Problem!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_files_are_checked_by_hash()
    {
        AuditTrail trail = Trail();
        using (RunFileWriter files = trail.OpenRunFile("RUN1"))
        {
            files.Append(new JsonObject { ["path"] = "a.log", ["ok"] = true });
            files.Append(new JsonObject { ["path"] = "b.log", ["ok"] = true });
            long lines = files.Lines;
            string sha = files.Close();
            trail.Append(AuditVerifier.RunFilesType, new JsonObject { ["file"] = files.RelativePath, ["sha256"] = sha, ["lines"] = lines }, "RUN1");
        }
        Assert.True(Verify().Ok);
        Assert.Equal(1, Verify().RunFilesChecked);

        string runFile = Path.Combine(_dir, "runs", "RUN1.files.ndjson");
        File.WriteAllText(runFile, File.ReadAllText(runFile).Replace("\"ok\":true", "\"ok\":false", StringComparison.Ordinal));
        Assert.Contains("was changed", Verify().Problem!.Message, StringComparison.Ordinal);

        File.Delete(runFile);
        Assert.Contains("missing", Verify().Problem!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unsigned_trail_is_flagged_and_a_wrong_key_is_caught()
    {
        Write(2, Trail(key: []));
        AuditVerification v = Verify();
        Assert.True(v.Ok);
        Assert.Equal(2, v.UnsignedEntries);
        Assert.Contains(v.Notes, n => n.Contains("not signed", StringComparison.Ordinal));

        Dispose();
        Write(2);
        Assert.Contains("signature", AuditVerifier.Verify(_dir, Encoding.UTF8.GetBytes("another-key")).Problem!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Concurrent_writers_in_several_trails_keep_one_chain()
    {
        var trails = Enumerable.Range(0, 4).Select(_ => new AuditTrail(_dir, Key, "w", "h")).ToArray();
        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 },
            i => trails[i % trails.Length].Append("test.concurrent", new JsonObject { ["i"] = i }));

        AuditVerification v = AuditVerifier.Verify(_dir, Key);
        Assert.True(v.Ok, v.Problem?.ToString());
        Assert.Equal(200, v.Entries);
    }

    [Fact]
    public void Export_returns_a_runs_entries_and_files()
    {
        AuditTrail trail = Trail();
        trail.Append("run.started", new JsonObject(), "RUN1");
        trail.Append("other", new JsonObject(), "RUN2");
        using (RunFileWriter files = trail.OpenRunFile("RUN1"))
        {
            files.Append(new JsonObject { ["path"] = "a.log" });
            string sha = files.Close();
            trail.Append(AuditVerifier.RunFilesType, new JsonObject { ["file"] = files.RelativePath, ["sha256"] = sha, ["lines"] = 1 }, "RUN1");
        }

        JsonObject doc = AuditVerifier.Export(_dir, "RUN1", Key);

        Assert.True(doc["trailVerified"]!.GetValue<bool>());
        Assert.Equal(2, doc["entries"]!.AsArray().Count);
        Assert.Equal("a.log", doc["files"]![0]!["path"]!.GetValue<string>());
    }

    [Fact]
    public void The_audit_folder_is_private_to_its_owner()
    {
        if (OperatingSystem.IsWindows()) return; // Windows uses inherited access rules.
        Write(1);
        Assert.Equal(PrivateDirectory.OwnerOnly, File.GetUnixFileMode(_dir));
    }

    [Fact]
    public void Run_ids_cannot_escape_the_runs_folder() =>
        Assert.Throws<ArgumentException>(() => Trail().OpenRunFile("../x"));

    [Fact]
    public void Diffs_hide_secrets_written_in_clear_text()
    {
        var before = JsonNode.Parse("""{ "remote": { "auth": { "token": "old-secret" } }, "a": 1, "report": { "reporters": [ { "type": "http" } ] } }""")!.AsObject();
        var after = JsonNode.Parse("""{ "remote": { "auth": { "token": "new-secret" } }, "a": 2, "b": "x", "audit": { "hmacKey": "${env:K}" } }""")!.AsObject();

        JsonArray diff = JsonDiff.Diff(before, after);
        string text = diff.ToJsonString();

        Assert.DoesNotContain("old-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("new-secret", text, StringComparison.Ordinal);
        Assert.True(text.Contains("\"***\"", StringComparison.Ordinal), text);
        Assert.Contains("${env:K}", text, StringComparison.Ordinal);
        var paths = diff.Select(c => c!["path"]!.GetValue<string>()).ToList();
        Assert.Equal(["a", "audit.hmacKey", "b", "remote.auth.token", "report.reporters"], paths);

        // A changed secret is still a change, just without its values.
        JsonNode token = diff.Single(c => c!["path"]!.GetValue<string>() == "remote.auth.token")!;
        Assert.Equal(JsonDiff.Hidden, token["old"]!.GetValue<string>());
        Assert.Equal(JsonDiff.Hidden, token["new"]!.GetValue<string>());
        Assert.True(token["secret"]!.GetValue<bool>());
    }

    /// <summary>Changes lines from <paramref name="from"/> on and rebuilds their hashes and chain, as an attacker without the key would.</summary>
    private void RewriteFrom(int from, Func<string, string> change)
    {
        string[] lines = File.ReadAllLines(Day);
        string prev = from == 0 ? AuditEntry.Genesis : AuditEntry.Parse(lines[from - 1]).Hash;
        for (int i = from; i < lines.Length; i++)
        {
            var o = JsonNode.Parse(i == from ? change(lines[i]) : lines[i])!.AsObject();
            o["prevHash"] = prev;
            o.Remove("hash");
            string mac = o["mac"]!.GetValue<string>();
            o.Remove("mac");
            string hash = Convert.ToHexStringLower(SHA256.HashData(AuditEntry.Canonical(o)));
            o["hash"] = hash;
            o["mac"] = mac; // The attacker cannot compute a new one.
            lines[i] = AuditEntry.Sort(o)!.ToJsonString();
            prev = hash;
        }
        File.WriteAllLines(Day, lines);
        File.WriteAllText(Path.Combine(_dir, AuditTrail.HeadFile),
            new JsonObject { ["seq"] = lines.Length, ["hash"] = prev }.ToJsonString());
    }

    private sealed class FixedTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
