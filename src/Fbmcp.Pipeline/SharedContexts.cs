// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using Fbma;
using Fbme;
using Fbmp;
using Fbmq;
using Fbmcp.Native;

namespace Fbmcp.Pipeline;

/// <summary>
/// One fbme and one fbmp context per distinct set of options, shared by every run of the process (docs/performance/shared-native-contexts.md).
/// Both libraries document their contexts as thread-safe and meant to be reused; a context per run gave every run
/// its own thread pool sized to the whole machine, and four runs at once peaked above the host's cores. Shared
/// contexts are sized from one CPU budget, so the agent stays inside it by construction, and more cores give more
/// throughput without retuning.
/// </summary>
internal static class SharedContexts
{
    private static readonly ConcurrentDictionary<(FbmeContextOptions Options, string? LicensePath), Lazy<FbmeContext>> Fbme = new();
    private static readonly ConcurrentDictionary<(FbmpContextOptions Options, string? LicensePath), Lazy<FbmpContext>> Fbmp = new();

    /// <summary>
    /// The cores the agent may keep busy: FBMCP_CPU_CORES (for example 4.5, the container's quota), or every
    /// logical core.
    /// </summary>
    public static double BudgetCores { get; } =
        double.TryParse(Environment.GetEnvironmentVariable("FBMCP_CPU_CORES"), NumberStyles.Float, CultureInfo.InvariantCulture, out double c) && c > 0
            ? Math.Min(c, Environment.ProcessorCount)
            : Environment.ProcessorCount;

    private static int BudgetPercent => (int)Math.Clamp(Math.Round(BudgetCores * 100 / Environment.ProcessorCount), 1, 100);

    private static int BudgetThreads => (int)Math.Ceiling(BudgetCores);

    /// <summary>
    /// The shared fbme context. Unset options follow the budget: threads and archives in flight equal the budgeted
    /// cores (one archive per core keeps the decoders busy, docs/performance/shared-native-contexts.md), and the CPU share is the budget's.
    /// </summary>
    public static FbmeContext ForFbme(FbmeContextOptions o, string? licensePath = null)
    {
        FbmeContextOptions sized = o with
        {
            Threads = o.Threads > 0 ? o.Threads : BudgetThreads,
            MaxActiveArchives = o.MaxActiveArchives > 0 ? o.MaxActiveArchives : BudgetThreads,
            MaxInnerArchives = o.MaxInnerArchives > 0 ? o.MaxInnerArchives : BudgetThreads,
            MaxOpenArchives = o.MaxOpenArchives > 0 ? o.MaxOpenArchives : 2 * BudgetThreads,
            MaxCpuPercent = o.MaxCpuPercent is > 0 and < 100 ? Math.Min(o.MaxCpuPercent, BudgetPercent) : BudgetPercent,
        };
        return Fbme.GetOrAdd((sized, licensePath), k => new Lazy<FbmeContext>(() => new FbmeContext(k.Options, k.LicensePath))).Value;
    }

    /// <summary>The shared fbmp context, sized like <see cref="ForFbme"/>.</summary>
    public static FbmpContext ForFbmp(FbmpContextOptions o, string? licensePath = null)
    {
        FbmpContextOptions sized = o with
        {
            Threads = o.Threads > 0 ? o.Threads : BudgetThreads,
            MaxCpuPercent = o.MaxCpuPercent is > 0 and < 100 ? Math.Min(o.MaxCpuPercent, BudgetPercent) : BudgetPercent,
        };
        return Fbmp.GetOrAdd((sized, licensePath), k => new Lazy<FbmpContext>(() => new FbmpContext(k.Options, k.LicensePath))).Value;
    }

    private static readonly ConcurrentDictionary<string, Lazy<FbmaContext>> Fbma = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Lazy<FbmqContext>> Fbmq = new(StringComparer.Ordinal);

    /// <summary>The shared fbma context of a license file (null: fbma's own search). fbma contexts hold only the license.</summary>
    public static FbmaContext ForFbma(string? licensePath)
    {
        NativeLibraries.LoadSource(NativeLibraries.FbmaName);
        return Fbma.GetOrAdd(licensePath ?? "", k => new Lazy<FbmaContext>(() => new FbmaContext(k.Length == 0 ? null : k))).Value;
    }

    /// <summary>The shared fbmq context of a license file (null: fbmq's own search). fbmq contexts hold only the license.</summary>
    public static FbmqContext ForFbmq(string? licensePath)
    {
        NativeLibraries.LoadSource(NativeLibraries.FbmqName);
        return Fbmq.GetOrAdd(licensePath ?? "", k => new Lazy<FbmqContext>(() => new FbmqContext(k.Length == 0 ? null : k))).Value;
    }
}
