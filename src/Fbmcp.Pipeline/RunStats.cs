// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Fbmcp.Pipeline;

/// <summary>
/// What a run cost, in the keys the portal reads from <c>run.result</c> (<c>result.stats.*</c>, docs/features/run-stats.md).
/// CPU and memory are the whole fbmcp-w process while the run was going, so runs that overlap share them.
/// </summary>
public sealed record RunStats
{
    /// <summary>Files read, and how many of them failed.</summary>
    public int Files { get; init; }

    public int FilesFailed { get; init; }

    /// <summary>Log records (lines) read.</summary>
    public ulong Records { get; init; }

    /// <summary>Size of the archives read, in bytes.</summary>
    public long Bytes { get; init; }

    /// <summary>Rows written, and rows the workflow refused.</summary>
    public ulong Rows { get; init; }

    public ulong Rejected { get; init; }

    public long DurationMs { get; init; }

    /// <summary>Rows per second over the whole run; null for a run under one second or without rows.</summary>
    public double? RowsPerSec { get; init; }

    /// <summary>Average and peak CPU use of the process, as a share of all cores (0-100); null when it was not measured.</summary>
    public double? CpuAvgPct { get; init; }

    public double? CpuPeakPct { get; init; }

    /// <summary>Peak working set of the process, in bytes.</summary>
    public long? RamPeakBytes { get; init; }
}

/// <summary>
/// Reads the process's CPU and memory every few seconds while a run goes on and sends a <c>run.resources</c> event
/// (<c>cpuPct</c>, <c>ramBytes</c>) for each reading, so the portal can draw them. It always reads once at the start
/// and once at the end, so even a short run has numbers.
/// </summary>
public sealed class ResourceSampler : IDisposable
{
    public const string EventType = "run.resources";

    private readonly Action<JsonObject> _emit;
    private readonly Func<(TimeSpan Cpu, long Ram)> _read;
    private readonly Func<DateTimeOffset> _now;
    private readonly int _cores;
    private readonly Timer? _timer;
    private readonly object _gate = new();
    private TimeSpan _lastCpu;
    private DateTimeOffset _lastTime;
    private double _cpuSum;
    private int _cpuCount;
    private double _cpuPeak;
    private long _ramPeak;
    private bool _any;
    private bool _stopped;

    public ResourceSampler(Action<JsonObject> emit, TimeSpan interval, Func<(TimeSpan Cpu, long Ram)>? read = null, Func<DateTimeOffset>? now = null)
    {
        _emit = emit;
        _read = read ?? ProcessReading;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _cores = Math.Max(1, Environment.ProcessorCount);
        (_lastCpu, _) = _read();
        _lastTime = _now();
        Sample();
        _timer = interval > TimeSpan.Zero ? new Timer(_ => Sample(), null, interval, interval) : null;
    }

    private static (TimeSpan Cpu, long Ram) ProcessReading()
    {
        using Process p = Process.GetCurrentProcess();
        return (p.TotalProcessorTime, p.WorkingSet64);
    }

    /// <summary>Takes one reading now and sends it.</summary>
    public void Sample()
    {
        lock (_gate)
        {
            if (_stopped) return;
            (TimeSpan cpu, long ram) = _read();
            DateTimeOffset now = _now();
            double wall = (now - _lastTime).TotalMilliseconds;
            double? pct = null;
            if (wall >= 1)
            {
                pct = Math.Clamp((cpu - _lastCpu).TotalMilliseconds / (wall * _cores) * 100, 0, 100);
                _cpuSum += pct.Value;
                _cpuCount++;
                _cpuPeak = Math.Max(_cpuPeak, pct.Value);
                _lastCpu = cpu;
                _lastTime = now;
            }
            _ramPeak = Math.Max(_ramPeak, ram);
            _any = true;
            var data = new JsonObject { ["ramBytes"] = ram };
            if (pct is { } p) data["cpuPct"] = Math.Round(p, 1);
            _emit(data);
        }
    }

    /// <summary>The average and peak of the readings so far (null CPU when no interval was long enough to measure).</summary>
    public (double? CpuAvg, double? CpuPeak, long? RamPeak) Summary()
    {
        lock (_gate)
        {
            return (_cpuCount > 0 ? Math.Round(_cpuSum / _cpuCount, 1) : null, _cpuCount > 0 ? Math.Round(_cpuPeak, 1) : null, _any ? _ramPeak : null);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_gate)
        {
            _stopped = true;
        }
    }
}
