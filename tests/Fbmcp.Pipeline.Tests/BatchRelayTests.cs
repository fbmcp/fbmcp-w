// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Fbmq;

namespace Fbmcp.Pipeline.Tests;

/// <summary>A source's batches copied and written on another thread while the read goes on (BatchRelay).</summary>
public sealed class BatchRelayTests
{
    /// <summary>A SQLite table of <paramref name="rows"/> rows: several fbmq batches of 4096.</summary>
    private static string Table(Fixture f, int rows)
    {
        string db = f.Input("relay.db");
        using var p = Process.Start(new ProcessStartInfo("sqlite3", [db]) { RedirectStandardInput = true, RedirectStandardError = true })!;
        p.StandardInput.Write(
            "CREATE TABLE events (id INTEGER PRIMARY KEY, ts INTEGER, level TEXT, msg TEXT);\n" +
            $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {rows}) " +
            "INSERT INTO events SELECT i, 1795000000 + i, CASE WHEN i % 3 = 0 THEN 'ERROR' ELSE 'INFO' END, " +
            "'message ' || i || CASE WHEN i % 7 = 0 THEN ' with \"quotes\" and é' ELSE '' END FROM n;\n");
        p.StandardInput.Close();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
        return db;
    }

    /// <summary>Reads the table with tags and probes, so every column of a batch is there.</summary>
    private static FbmqStatus ReadEach(string db, Func<RecordBatchView, bool> onBatch)
    {
        FbmqContext context = SharedContexts.ForFbmq(null);
        using FbmqFilter error = FbmqFilter.Attribute("level", FbmqTextOp.Equals, "ERROR");
        using FbmqFilter quotes = FbmqFilter.Text(FbmqTextOp.Contains, "quotes");
        using var session = new FbmqSession(context,
            new FbmqSource { Driver = "sqlite", Connection = db, Table = "events", TimeColumn = "ts" },
            tags: [error], probes: [quotes]);
        using FbmqResults r = session.ReadEach(b => onBatch(RecordBatchView.Of(b)));
        return r.Status;
    }

    /// <summary>Every column of record <paramref name="i"/> as text, to compare after the batch is gone.</summary>
    private static string Describe(in RecordBatchView v, int i)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(v.InputIndex).Append('|').Append(v.TimestampNs(i)).Append('|').Append(v.TimeFlags(i)).Append('|')
          .Append(v.Flags(i)).Append('|').Append(v.ByteOffset(i)).Append('|').Append(v.LineNumber(i)).Append('|')
          .Append(v.TagMask(i)).Append('|').Append(v.ProbePassed(i, 0)).Append('|')
          .Append(Convert.ToHexString(v.Raw(i))).Append('|').Append(v.AttrBegin(i)).Append('|').Append(v.AttrCount(i));
        for (int a = v.AttrBegin(i); a < v.AttrBegin(i) + v.AttrCount(i); a++)
        {
            sb.Append('|').Append(Convert.ToHexString(v.AttrKey(a))).Append('=').Append(Convert.ToHexString(v.AttrValue(a)));
        }
        return sb.ToString();
    }

    [Fact]
    public void A_copy_holds_every_column_of_the_batch()
    {
        using var f = new Fixture();
        string db = Table(f, 10_000);
        var copies = new List<BatchCopy>();
        var views = new List<RecordBatchView>();
        var want = new List<string>();
        try
        {
            FbmqStatus status = ReadEach(db, batch =>
            {
                var copy = new BatchCopy();
                copies.Add(copy);
                views.Add(batch.CopyTo(copy));
                for (int i = 0; i < batch.Count; i++) want.Add(Describe(batch, i));
                return true;
            });
            Assert.Equal(FbmqStatus.Ok, status);
            // The read is over and fbmq's batch memory reused or freed: the copies must stand on their own.
            Assert.True(views.Count >= 3, $"{views.Count} batches");
            int k = 0, tagged = 0, probed = 0;
            foreach (RecordBatchView v in views)
            {
                Assert.True(v.HasTags);
                Assert.Equal(1, v.ProbeWords);
                for (int i = 0; i < v.Count; i++, k++)
                {
                    Assert.Equal(want[k], Describe(v, i));
                    if ((v.TagMask(i) & 2) != 0) tagged++;
                    if (v.ProbePassed(i, 0)) probed++;
                }
            }
            Assert.Equal(10_000, k);
            Assert.Equal(3_333, tagged);
            Assert.Equal(1_428, probed);
        }
        finally
        {
            foreach (BatchCopy c in copies) c.Dispose();
        }
    }

    [Fact]
    public void Batches_are_written_whole_and_in_order_while_the_read_goes_on()
    {
        using var f = new Fixture();
        const int rows = 60_000;
        string db = Table(f, rows);
        var lines = new List<ulong>();
        int writes = 0, batchesWritten = 0;
        using (var relay = new BatchRelay(views =>
               {
                   writes++;
                   foreach (RecordBatchView v in views)
                   {
                       batchesWritten++;
                       for (int i = 0; i < v.Count; i++) lines.Add(v.LineNumber(i));
                   }
                   Thread.Sleep(5); // A slow writer: batches wait and are written together.
                   return true;
               }))
        {
            int posted = 0;
            Assert.Equal(FbmqStatus.Ok, ReadEach(db, b =>
            {
                posted++;
                return relay.Post(b);
            }));
            Assert.True(relay.Complete());
            Assert.Equal(posted, batchesWritten);
        }
        Assert.Equal(rows, lines.Count);
        for (int i = 0; i < rows; i++)
        {
            Assert.Equal((ulong)(i + 1), lines[i]);
        }
        Assert.True(writes < batchesWritten, $"{writes} writes of {batchesWritten} batches: none was grouped");
    }

    /// <summary>
    /// Reads 200,000 rows (about 49 batches) through a relay whose first write holds until the queue is full and the
    /// read waits in Post, then ends with <paramref name="end"/>: the writer stops or fails while the read is blocked.
    /// </summary>
    private static async Task<(FbmqStatus Status, int Held, int Posted, bool Refused, BatchRelay Relay)> ReadIntoHeldWriter(
        Fixture f, Func<bool> end)
    {
        string db = Table(f, 200_000);
        using var hold = new ManualResetEventSlim(false);
        int held = 0; // What the first write took: one batch, or more when the writer thread started late.
        var relay = new BatchRelay(batches =>
        {
            Volatile.Write(ref held, batches.Count);
            hold.Wait();
            return end();
        });
        int posted = 0;
        bool refused = false;
        Task<FbmqStatus> read = Task.Run(() => ReadEach(db, b =>
        {
            if (!relay.Post(b))
            {
                refused = true;
                return false;
            }
            Interlocked.Increment(ref posted);
            return true;
        }));
        // The held write and a full queue behind it: the next Post waits.
        var waited = Stopwatch.StartNew();
        while ((Volatile.Read(ref held) == 0 || Volatile.Read(ref posted) < BatchRelay.MaxBatches + Volatile.Read(ref held))
            && waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(10);
        }
        await Task.Delay(200);
        Assert.True(Volatile.Read(ref held) > 0, "the writer never started");
        Assert.Equal(BatchRelay.MaxBatches + Volatile.Read(ref held), Volatile.Read(ref posted));
        hold.Set();
        FbmqStatus status = await read.WaitAsync(TimeSpan.FromSeconds(60));
        return (status, held, posted, refused, relay);
    }

    [Fact]
    public async Task A_writer_that_stops_ends_the_read()
    {
        using var f = new Fixture();
        int writes = 0;
        (FbmqStatus status, int held, int posted, bool refused, BatchRelay relay) = await ReadIntoHeldWriter(f, () =>
        {
            writes++;
            return false;
        });
        using (relay)
        {
            Assert.True(refused, "the read went on after the writer stopped");
            Assert.Equal(FbmqStatus.Cancelled, status);
            Assert.Equal(BatchRelay.MaxBatches + held, posted);
            Assert.False(relay.Complete());
            Assert.Equal(1, writes);
        }
    }

    [Fact]
    public async Task What_the_writer_throws_comes_back_from_complete()
    {
        using var f = new Fixture();
        (FbmqStatus status, int held, int posted, bool refused, BatchRelay relay) =
            await ReadIntoHeldWriter(f, () => throw new InvalidDataException("the destination broke"));
        using (relay)
        {
            Assert.True(refused, "the read went on after the writer failed");
            Assert.Equal(FbmqStatus.Cancelled, status);
            Assert.Equal(BatchRelay.MaxBatches + held, posted);
            InvalidDataException e = Assert.Throws<InvalidDataException>(() => relay.Complete());
            Assert.Equal("the destination broke", e.Message);
        }
    }

    [Fact]
    public async Task A_read_far_ahead_of_its_writer_waits_instead_of_queuing_everything()
    {
        using var f = new Fixture();
        string db = Table(f, 200_000); // About 49 batches: more than the queue holds.
        int writing = 0, mostWaiting = 0;
        using var release = new ManualResetEventSlim(false);
        using var relay = new BatchRelay(views =>
        {
            mostWaiting = Math.Max(mostWaiting, views.Count);
            if (Interlocked.Increment(ref writing) == 1) release.Wait();
            return true;
        });
        Task<FbmqStatus> read = Task.Run(() => ReadEach(db, b => relay.Post(b)));
        // The first write holds; the read fills the queue and then must wait.
        Assert.NotSame(read, await Task.WhenAny(read, Task.Delay(1500)));
        release.Set();
        Assert.Equal(FbmqStatus.Ok, await read.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.True(relay.Complete());
        Assert.True(mostWaiting <= BatchRelay.MaxBatches, $"{mostWaiting} batches waited");
    }
}
