// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Runtime.ExceptionServices;

namespace Fbmcp.Pipeline;

/// <summary>
/// Lets a source's read and the writing of its rows run at the same time. fbma and fbmq hand over one batch of at
/// most 4096 records at a time, valid only during their callback; written there, the read waits for every batch's
/// JSON, and each write has too few records to keep every core busy. The relay copies each batch
/// (<see cref="RecordBatchView.CopyTo"/>) and one thread writes all the batches waiting, in order, in one call, as
/// a file's batches are. At most <see cref="MaxBatches"/> batches or <see cref="MaxBytes"/> bytes wait, besides those
/// being written; then the read waits for the writer. One batch larger than that is let in alone.
/// </summary>
internal sealed class BatchRelay : IDisposable
{
    internal const int MaxBatches = 32;
    internal const long MaxBytes = 128L << 20;

    /// <summary>A copy larger than this is freed after its write, so one huge batch does not hold memory for the run.</summary>
    internal const ulong KeepBytes = 16UL << 20;

    private readonly Func<IReadOnlyList<RecordBatchView>, bool> _write;
    private readonly object _gate = new();
    private readonly Queue<(BatchCopy Copy, RecordBatchView View)> _queue = new();
    private readonly Stack<BatchCopy> _free = new();
    private readonly List<BatchCopy> _all = new();
    private readonly Thread _thread;
    private long _queuedBytes;
    private bool _completing;
    private bool _stopped;
    private Exception? _failure;

    /// <param name="write">Writes batches, in order; false stops the read.</param>
    public BatchRelay(Func<IReadOnlyList<RecordBatchView>, bool> write)
    {
        _write = write;
        _thread = new Thread(Run) { IsBackground = true, Name = "fbmcp source writer" };
        _thread.Start();
    }

    /// <summary>Queues a copy of <paramref name="batch"/>. False once the writer stopped or failed: the read ends.</summary>
    public bool Post(in RecordBatchView batch)
    {
        BatchCopy copy;
        lock (_gate)
        {
            if (_stopped) return false;
            copy = _free.Count > 0 ? _free.Pop() : NewCopy();
        }
        RecordBatchView view = batch.CopyTo(copy);
        long bytes = (long)copy.Used;
        lock (_gate)
        {
            // One batch always fits, however large: a read never waits on an empty queue.
            while (!_stopped && _queue.Count > 0 && (_queue.Count >= MaxBatches || _queuedBytes + bytes > MaxBytes))
            {
                Monitor.Wait(_gate);
            }
            if (_stopped)
            {
                _free.Push(copy);
                return false;
            }
            _queue.Enqueue((copy, view));
            _queuedBytes += bytes;
            Monitor.PulseAll(_gate);
            return true;
        }
    }

    /// <summary>
    /// Waits until every queued batch is written. Throws what the writer threw. True when every batch was written,
    /// false when the writer stopped taking them.
    /// </summary>
    public bool Complete()
    {
        lock (_gate)
        {
            _completing = true;
            Monitor.PulseAll(_gate);
        }
        _thread.Join();
        if (_failure is { } failure)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
        return !_stopped;
    }

    /// <summary>Stops the writer without waiting for the queue, and frees the copies.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _stopped = true;
            _completing = true;
            Monitor.PulseAll(_gate);
        }
        _thread.Join();
        foreach (BatchCopy c in _all)
        {
            c.Dispose();
        }
        _all.Clear();
    }

    private BatchCopy NewCopy()
    {
        var c = new BatchCopy();
        _all.Add(c);
        return c;
    }

    private void Run()
    {
        var copies = new List<BatchCopy>(MaxBatches);
        var views = new List<RecordBatchView>(MaxBatches);
        while (true)
        {
            lock (_gate)
            {
                while (_queue.Count == 0 && !_completing && !_stopped)
                {
                    Monitor.Wait(_gate);
                }
                if (_stopped || _queue.Count == 0)
                {
                    return; // Stopped, or completing with nothing left.
                }
                // Every batch waiting, in one write.
                while (_queue.Count > 0)
                {
                    (BatchCopy copy, RecordBatchView view) = _queue.Dequeue();
                    copies.Add(copy);
                    views.Add(view);
                }
                _queuedBytes = 0;
                Monitor.PulseAll(_gate);
            }
            bool ok;
            try
            {
                ok = _write(views);
            }
            catch (Exception ex)
            {
                _failure = ex;
                ok = false;
            }
            lock (_gate)
            {
                foreach (BatchCopy c in copies)
                {
                    if (c.Used > KeepBytes) c.Dispose(); // Reserve allocates again when it is reused.
                    _free.Push(c);
                }
                copies.Clear();
                views.Clear();
                if (!ok)
                {
                    _stopped = true;
                    while (_queue.Count > 0)
                    {
                        _free.Push(_queue.Dequeue().Copy);
                    }
                    _queuedBytes = 0;
                    Monitor.PulseAll(_gate);
                    return;
                }
            }
        }
    }
}
