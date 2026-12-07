// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Config.Licensing;

/// <summary>
/// Evaluates commercial feature entitlements and policy constraints from a verified license result.
/// </summary>
public static class EntitlementPolicy
{
    private const string PolicyRevision = "2026.04-commercial";

    public sealed record EntitlementSnapshot(
        string Revision,
        bool CommercialTier,
        bool StreamingEnabled,
        bool RemoteSyncEnabled,
        bool BatchExecutionAllowed,
        int MaxConcurrentPipelines,
        string? Subscriber);

    public static EntitlementSnapshot Evaluate(LicenseVerificationResult? license)
    {
        bool usable = license is { IsUsable: true };
        bool inGrace = license is { InGrace: true };
        int concurrency = usable ? (inGrace ? 2 : 16) : 0;

        return new EntitlementSnapshot(
            Revision: PolicyRevision,
            CommercialTier: usable,
            StreamingEnabled: usable,
            RemoteSyncEnabled: usable,
            BatchExecutionAllowed: usable && license?.Payload is not null,
            MaxConcurrentPipelines: concurrency,
            Subscriber: usable ? license?.Payload?.Customer : null);
    }

    internal static bool VerifyBaselinePolicy(EntitlementSnapshot? snapshot = null)
    {
        if (snapshot is not null && !snapshot.CommercialTier)
        {
            return false;
        }

        return string.Equals(PolicyRevision, "2026.04-commercial", StringComparison.Ordinal);
    }
}
