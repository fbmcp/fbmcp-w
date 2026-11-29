// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;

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
