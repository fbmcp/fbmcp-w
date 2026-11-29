// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Fbmcp.Pipeline;

namespace Fbmcp.Remote;

/// <summary>Sends every event to several observers, in order.</summary>
public sealed class CompositeObserver(params IRunObserver[] observers) : IRunObserver
{
    public void OnEvent(RunEvent e)
    {
        foreach (IRunObserver o in observers)
        {
            o.OnEvent(e);
        }
    }
}

/// <summary>
/// Streams a run's events to <c>POST /runs/{runId}/events</c> in order and in batches, from a
/// background task, so a slow API never slows the run. <see cref="CompleteAsync"/> adds the
/// <c>run.result</c> event and waits until everything was sent (or gives up after a deadline).
/// </summary>
public sealed class RemoteEventsObserver : IRunObserver, IDisposable
{
    public const string RunResultType = "run.result";

    private readonly IRemoteApi _api;
    private readonly string _runId;
    private readonly string _agentId;
    private readonly string _workId;
    private readonly int _batchSize;
    private readonly TimeSpan _flushInterval;
    private readonly Channel<RemoteRunEvent> _queue = Channel.CreateUnbounded<RemoteRunEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _pump;
    private readonly CancellationTokenSource _stop = new();
    private long _seq;

    public RemoteEventsObserver(IRemoteApi api, string runId, string agentId, string workId, int batchSize = 200, TimeSpan? flushInterval = null)
    {
        _api = api;
        _runId = runId;
        _agentId = agentId;
        _workId = workId;
        _batchSize = batchSize;
        _flushInterval = flushInterval ?? TimeSpan.FromSeconds(1);
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>The last error from the API, if sending failed for good.</summary>
    public string? Error { get; private set; }

    public void OnEvent(RunEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        Enqueue(e.Type, e.Time, e.Data);
    }

    private void Enqueue(string type, DateTimeOffset time, JsonObject data) =>
        _queue.Writer.TryWrite(new RemoteRunEvent { Seq = Interlocked.Increment(ref _seq), Type = type, Time = time, Data = data });

    /// <summary>Sends the result and everything still queued. True if the API got it all.</summary>
    public async Task<bool> CompleteAsync(RunResult result, TimeSpan deadline)
    {
        var data = (JsonObject)JsonSerializer.SerializeToNode(result, PipelineJsonContext.Default.RunResult)!;
        Enqueue(RunResultType, DateTimeOffset.UtcNow, data);
        _queue.Writer.TryComplete();
        _stop.CancelAfter(deadline);
        try
        {
            await _pump.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Error ??= "the run events could not all be sent before the deadline";
        }
        return Error is null;
    }

    /// <summary>Stops sending. Events not sent yet are dropped; call <see cref="CompleteAsync"/> first.</summary>
    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _stop.Cancel();
        try
        {
            _pump.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // Stopped on purpose.
        }
        _stop.Dispose();
    }

    private async Task PumpAsync()
    {
        var batch = new List<RemoteRunEvent>(_batchSize);
        ChannelReader<RemoteRunEvent> reader = _queue.Reader;
        while (await reader.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
        {
            // Gather what arrives in one flush interval, up to a batch.
            using (var window = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                window.CancelAfter(_flushInterval);
                try
                {
                    while (batch.Count < _batchSize)
                    {
                        if (reader.TryRead(out RemoteRunEvent? e)) batch.Add(e);
                        else if (!await reader.WaitToReadAsync(window.Token).ConfigureAwait(false)) break;
                    }
                }
                catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
                {
                    // The window closed: send what we have.
                }
            }
            if (batch.Count == 0) continue;

            var body = new RunEventBatch { AgentId = _agentId, WorkId = _workId, Events = [.. batch] };
            for (TimeSpan delay = TimeSpan.FromSeconds(1); ; delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(30).Ticks)))
            {
                try
                {
                    await _api.PostRunEventsAsync(_runId, body, _stop.Token).ConfigureAwait(false);
                    Error = null;
                    break;
                }
                catch (RemoteApiException ex)
                {
                    // The same batch is sent again; seq makes that safe for the API.
                    Error = ex.Message;
                    await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
                }
            }
            batch.Clear();
        }
    }
}
