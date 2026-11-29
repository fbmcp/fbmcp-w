// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Collections.Concurrent;

namespace Fbmcp.Pipeline;

/// <summary>
/// A bounded byte pipe from the bridge to fbmdr's reader thread. The writer fills a buffer
/// and hands it over in chunks; when the queue is full the writer waits (back-pressure, so
/// memory stays bounded). When the reader stops, writes return false instead of blocking.
/// One writer at a time.
/// </summary>
internal sealed class ChunkPipe : IDisposable
{
    private readonly BlockingCollection<byte[]> _queue;
    private readonly CancellationTokenSource _readerGone = new();
    private readonly ArrayBufferWriter<byte> _buffer = new(1 << 20);

    public ChunkPipe(int capacity = 16, int chunkBytes = 1 << 20)
    {
        _queue = new BlockingCollection<byte[]>(capacity);
        ChunkBytes = chunkBytes;
        Reader = new ReadStream(this);
    }

    public int ChunkBytes { get; }

    /// <summary>Where the writer writes. Call <see cref="FlushIfFull"/> after each record.</summary>
    public IBufferWriter<byte> Writer => _buffer;

    /// <summary>The stream fbmdr reads from.</summary>
    public Stream Reader { get; }

    public bool ReaderStopped => _readerGone.IsCancellationRequested;

    /// <summary>Hands the buffer over once it holds a full chunk. False if the reader stopped.</summary>
    public bool FlushIfFull() => _buffer.WrittenCount < ChunkBytes || Flush();

    /// <summary>Hands the buffer over. False if the reader stopped.</summary>
    public bool Flush()
    {
        if (_buffer.WrittenCount == 0)
        {
            return !ReaderStopped;
        }
        byte[] chunk = _buffer.WrittenSpan.ToArray();
        _buffer.ResetWrittenCount();
        try
        {
            _queue.Add(chunk, _readerGone.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false; // Already completed.
        }
    }

    /// <summary>Ends the input: the reader sees end of stream after the last chunk.</summary>
    public void CompleteWriting()
    {
        Flush();
        _queue.CompleteAdding();
    }

    /// <summary>Called when the reader is done, so a waiting writer wakes up.</summary>
    public void StopReader() => _readerGone.Cancel();

    public void Dispose()
    {
        _readerGone.Dispose();
        _queue.Dispose();
    }

    private sealed class ReadStream(ChunkPipe pipe) : Stream
    {
        private byte[] _current = [];
        private int _at;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            while (_at == _current.Length)
            {
                if (!pipe._queue.TryTake(out byte[]? next, Timeout.Infinite))
                {
                    return 0; // Completed and empty: end of stream.
                }
                _current = next;
                _at = 0;
            }
            int n = Math.Min(buffer.Length, _current.Length - _at);
            _current.AsSpan(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
