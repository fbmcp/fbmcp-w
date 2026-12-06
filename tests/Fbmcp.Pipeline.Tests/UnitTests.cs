// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using Fbme;

namespace Fbmcp.Pipeline.Tests;

public class UnitTests
{
    [Fact]
    public void Run_ids_are_ulids_that_sort_by_time()
    {
        string a = RunIds.New(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        string b = RunIds.New(new DateTimeOffset(2026, 1, 1, 0, 0, 1, TimeSpan.Zero));

        Assert.True(RunIds.IsValid(a));
        Assert.Equal(26, a.Length);
        Assert.True(string.CompareOrdinal(a, b) < 0);
        Assert.NotEqual(RunIds.New(), RunIds.New());
    }

    [Fact]
    public void A_file_fbme_refuses_keeps_the_status_detail()
    {
        var tooBig = new FbmeFileRecord { Path = "GenTrace.xml", Status = FbmeStatus.LimitExceeded, StatusDetail = 2 };

        FileResult r = Extraction.Failed(tooBig, FileRoute.Stream, null);

        Assert.Equal("LimitExceeded", r.ExtractStatus);
        Assert.Equal(2, r.ExtractStatusDetail);
        Assert.StartsWith("fbme: LimitExceeded (detail 2: the file is too big to deliver whole;", r.Error, StringComparison.Ordinal);
        Assert.Contains("\"extractStatusDetail\": 2", System.Text.Json.JsonSerializer.Serialize(r, PipelineJsonContext.Default.FileResult), StringComparison.Ordinal);

        var unsupported = tooBig with { Status = FbmeStatus.Unsupported, StatusDetail = 12 };
        Assert.Equal("fbme: Unsupported (detail 12)", Extraction.FbmeError(unsupported));
        Assert.Null(Extraction.Failed(tooBig with { Status = FbmeStatus.Ok }, FileRoute.Stream, "x").ExtractStatusDetail);
    }

    [Fact]
    public async Task The_pipe_hands_bytes_over_in_order()
    {
        using var pipe = new ChunkPipe(capacity: 2, chunkBytes: 4);
        var reader = Task.Run(() =>
        {
            using var ms = new MemoryStream();
            pipe.Reader.CopyTo(ms);
            return ms.ToArray();
        });
        for (int i = 0; i < 100; i++)
        {
            pipe.Writer.Write<byte>([(byte)i]);
            Assert.True(pipe.FlushIfFull());
        }
        pipe.CompleteWriting();

        Assert.Equal(Enumerable.Range(0, 100).Select(i => (byte)i), await reader.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_writer_does_not_block_when_the_reader_stopped()
    {
        using var pipe = new ChunkPipe(capacity: 1, chunkBytes: 1);
        pipe.Writer.Write<byte>([1]);
        Assert.True(pipe.Flush()); // Fills the queue.

        var writer = Task.Run(() =>
        {
            pipe.Writer.Write<byte>([2]);
            return pipe.Flush(); // Waits: the queue is full.
        });
        await Task.Delay(200);
        Assert.False(writer.IsCompleted);
        pipe.StopReader();

        Assert.False(await writer.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}

public sealed class RunStatsAndBackupStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fbmcp-store-" + Guid.NewGuid().ToString("N"));

    public RunStatsAndBackupStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void Put(string relative, int bytes)
    {
        string path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    [Fact]
    public void Measure_counts_the_files_and_their_size_but_not_unfinished_copies()
    {
        Put("2026-12-01/c1/a.cab", 100);
        Put("failed/2026-12-01/c1/b.cab", 50);
        Put("2026-12-02/c2/c.cab.partial", 999);
        BackupUsage u = BackupStore.Measure(_dir);
        Assert.Equal(2, u.Archives);
        Assert.Equal(150, u.Bytes);
        Assert.Equal(new BackupUsage(0, 0), BackupStore.Measure(Path.Combine(_dir, "none")));
    }

    [Fact]
    public void Prune_removes_only_day_folders_older_than_the_retention()
    {
        Put("2026-11-01/c/old.cab", 1);
        Put("2026-12-05/c/new.cab", 1);
        Put("failed/2026-11-02/c/old.cab", 1);
        Put("notes/2020-01-01.txt", 1);
        Put("2020-01-01-backup/c/x.cab", 1);
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

        Assert.Empty(BackupStore.Prune(_dir, null, now));
        Assert.Empty(BackupStore.Prune(_dir, 0, now));
        Assert.Equal(2, BackupStore.Prune(_dir, 30, now).Count);

        Assert.False(Directory.Exists(Path.Combine(_dir, "2026-11-01")));
        Assert.False(Directory.Exists(Path.Combine(_dir, "failed", "2026-11-02")));
        Assert.True(Directory.Exists(Path.Combine(_dir, "2026-12-05")));
        Assert.True(File.Exists(Path.Combine(_dir, "notes", "2020-01-01.txt")));
        Assert.True(Directory.Exists(Path.Combine(_dir, "2020-01-01-backup")));
    }

    [Fact]
    public void The_sampler_reports_cpu_and_memory_and_their_average_and_peak()
    {
        var events = new List<System.Text.Json.Nodes.JsonObject>();
        DateTimeOffset t = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
        TimeSpan cpu = TimeSpan.Zero;
        long ram = 100;
        using var sampler = new ResourceSampler(events.Add, TimeSpan.Zero, () => (cpu, ram), () => t);
        int cores = Environment.ProcessorCount;

        t = t.AddSeconds(2);
        cpu += TimeSpan.FromSeconds(1) * cores / 2; // half of all cores busy
        ram = 300;
        sampler.Sample();
        t = t.AddSeconds(2);
        cpu += TimeSpan.FromSeconds(2) * cores; // all cores
        ram = 200;
        sampler.Sample();

        Assert.Equal(3, events.Count);
        Assert.Null(events[0]["cpuPct"]);
        Assert.Equal(25.0, events[1]["cpuPct"]!.GetValue<double>());
        Assert.Equal(100.0, events[2]["cpuPct"]!.GetValue<double>());
        (double? avg, double? peak, long? ramPeak) = sampler.Summary();
        Assert.Equal(62.5, avg);
        Assert.Equal(100.0, peak);
        Assert.Equal(300, ramPeak);
    }
}
