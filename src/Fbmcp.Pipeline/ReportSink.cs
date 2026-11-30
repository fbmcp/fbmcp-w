// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Model;
using Fbmcp.Native.Fbmp;
using Fbmdr;

namespace Fbmcp.Pipeline;

/// <summary>
/// The report stage: one fbmdr context fed with NDJSON while extraction and parsing run.
/// fbmdr reads on its own thread; <see cref="Write"/> may be called from any thread.
/// </summary>
internal sealed class ReportSink : IDisposable
{
    private readonly FbmdrContext _context;
    private readonly ChunkPipe _pipe = new();
    private readonly NdjsonRecordWriter _writer;
    private readonly SummaryAggregator? _summary;
    private readonly Task<ReportStats> _reader;
    private readonly object _gate = new();
    private bool _completed;

    public ReportSink(string fbmdrConfig, BridgeConfig bridge, RowContext? row = null, SummaryAggregator? summary = null)
    {
        _context = FbmdrContext.FromConfig(fbmdrConfig);
        _writer = new NdjsonRecordWriter(bridge, row);
        _summary = summary;
        _reader = Task.Factory.StartNew(
            () =>
            {
                try
                {
                    return _context.ReportStream(_pipe.Reader);
                }
                finally
                {
                    _pipe.StopReader();
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>False once fbmdr stopped reading (it failed or was cancelled): stop producing.</summary>
    public bool Accepting => !_pipe.ReaderStopped;

    /// <summary>Writes a file's records. Returns false if fbmdr stopped reading.</summary>
    public bool Write(FbmpResults results, FileSource source)
    {
        lock (_gate)
        {
            if (_completed || _pipe.ReaderStopped)
            {
                return false;
            }
            bool ok = true;
            long written = _writer.Write(results, source, _pipe.Writer, () => ok = _pipe.FlushIfFull());
            if (_summary is not null)
            {
                for (int i = 0; i < written; i++)
                {
                    _summary.Add(results[i], source);
                }
            }
            return ok && _pipe.Flush();
        }
    }

    /// <summary>Ends the input and waits for fbmdr. Throws <see cref="FbmdrException"/> if the report failed.</summary>
    public ReportStats Complete()
    {
        lock (_gate)
        {
            if (!_completed)
            {
                _completed = true;
                _pipe.CompleteWriting();
            }
        }
        return _reader.GetAwaiter().GetResult();
    }

    /// <summary>Asks fbmdr to stop. <see cref="Complete"/> then throws with status Cancelled.</summary>
    public void Cancel() => _context.Cancel();

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_completed)
            {
                _completed = true;
                _context.Cancel();
                _pipe.CompleteWriting();
            }
        }
        try
        {
            _reader.GetAwaiter().GetResult();
        }
        catch (FbmdrException)
        {
            // Already reported by Complete, or the run is being torn down.
        }
        _context.Dispose();
        _pipe.Dispose();
    }
}
