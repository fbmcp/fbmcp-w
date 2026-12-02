// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using Fbmcp.Native.Fbme;
using Fbmcp.Native.Fbmp;

namespace Fbmcp.Pipeline;

/// <summary>
/// One fbme and one fbmp context per distinct set of options, shared by every run of the process (docs/plan.md 2.6).
/// Both libraries document their contexts as thread-safe and meant to be reused; a context per run gave every run
/// its own thread pool sized to the whole machine, and four runs at once peaked above the host's cores. Shared
/// contexts are sized from one CPU budget, so the agent stays inside it by construction, and more cores give more
/// throughput without retuning.
/// </summary>
internal static class SharedContexts
{
    private static readonly ConcurrentDictionary<FbmeContextOptions, Lazy<FbmeContext>> Fbme = new();
    private static readonly ConcurrentDictionary<FbmpContextOptions, Lazy<FbmpContext>> Fbmp = new();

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
    /// cores (one archive per core keeps the decoders busy, docs/plan.md 12), and the CPU share is the budget's.
    /// </summary>
    public static FbmeContext ForFbme(FbmeContextOptions o)
    {
        FbmeContextOptions sized = o with
        {
            Threads = o.Threads > 0 ? o.Threads : BudgetThreads,
            MaxActiveArchives = o.MaxActiveArchives > 0 ? o.MaxActiveArchives : BudgetThreads,
            MaxInnerArchives = o.MaxInnerArchives > 0 ? o.MaxInnerArchives : BudgetThreads,
            MaxOpenArchives = o.MaxOpenArchives > 0 ? o.MaxOpenArchives : 2 * BudgetThreads,
            MaxCpuPercent = o.MaxCpuPercent is > 0 and < 100 ? Math.Min(o.MaxCpuPercent, BudgetPercent) : BudgetPercent,
        };
        return Fbme.GetOrAdd(sized, k => new Lazy<FbmeContext>(() => new FbmeContext(k))).Value;
    }

    /// <summary>The shared fbmp context, sized like <see cref="ForFbme"/>.</summary>
    public static FbmpContext ForFbmp(FbmpContextOptions o)
    {
        FbmpContextOptions sized = o with
        {
            Threads = o.Threads > 0 ? o.Threads : BudgetThreads,
            MaxCpuPercent = o.MaxCpuPercent is > 0 and < 100 ? Math.Min(o.MaxCpuPercent, BudgetPercent) : BudgetPercent,
        };
        return Fbmp.GetOrAdd(sized, k => new Lazy<FbmpContext>(() => new FbmpContext(k))).Value;
    }
}
