// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Native.Fbmp;

/// <summary>Context settings. Zero means the fbmp default.</summary>
public sealed record FbmpContextOptions
{
    /// <summary>0 means the number of performance cores.</summary>
    public int Threads { get; init; }

    /// <summary>0 means MemoryBudgetPercent of RAM, at most MaxMemoryBudget.</summary>
    public ulong MemoryBudget { get; init; }

    /// <summary>1-100; 0 means 100.</summary>
    public int MaxCpuPercent { get; init; }

    /// <summary>When MemoryBudget is 0: share of RAM, 1-100; 0 means 75.</summary>
    public int MemoryBudgetPercent { get; init; }

    /// <summary>When MemoryBudget is 0: upper bound of the budget; 0 means 16 GB.</summary>
    public ulong MaxMemoryBudget { get; init; }
}

/// <summary>An fbmp context: its threads and memory budget. Sessions are made from it.</summary>
public sealed unsafe class FbmpContext : IDisposable
{
    internal FbmpContextHandle Handle { get; }

    public FbmpContext(FbmpContextOptions? options = null)
    {
        FbmpContextOptionsNative native;
        FbmpNative.fbmp_context_options_init(&native);
        if (options is not null)
        {
            native.Threads = options.Threads;
            native.MemoryBudget = options.MemoryBudget;
            native.MaxCpuPercent = options.MaxCpuPercent;
            native.MemoryBudgetPercent = options.MemoryBudgetPercent;
            native.MaxMemoryBudget = options.MaxMemoryBudget;
        }
        nint ctx = FbmpNative.fbmp_context_create_with(&native);
        if (ctx == 0)
        {
            throw new FbmpException(FbmpStatus.OutOfMemory, "fbmp_context_create_with failed");
        }
        Handle = HandleExtensions.Wrap<FbmpContextHandle>(ctx);
    }

    /// <summary>The version of the loaded fbmp library.</summary>
    public static string Version => FbmpNative.Version();

    /// <summary>The resolved thread count, after defaults and clamping.</summary>
    public int Threads => FbmpNative.fbmp_context_threads(Handle.DangerousGetHandle());

    /// <summary>The resolved memory budget in bytes.</summary>
    public ulong MemoryBudget => FbmpNative.fbmp_context_memory_budget(Handle.DangerousGetHandle());

    /// <summary>The resolved CPU limit.</summary>
    public int MaxCpuPercent => FbmpNative.fbmp_context_max_cpu_percent(Handle.DangerousGetHandle());

    public void Dispose() => Handle.Dispose();
}
