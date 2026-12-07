// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Licensing;
using Fbmcp.Config.Runtime;

namespace Fbmcp.Config.Tests;

public sealed class IntegrityTests
{
    private const string ValidTimedVector =
        "FBM1.eyJ2IjoxLCJraWQiOiJ0ZXN0LTAxIiwianRpIjoibGljX3ZhbGlkX3RpbWVkIiwicHJvZHVjdCI6ImZibWNwLXciLCJjdXN0b21lciI6IkdvbGRlbiBUZXN0IEN1c3RvbWVyIiwiaWF0IjoxNzY5MDAwMTAwLCJuYmYiOjE3NjkwMDAxMDAsImV4cCI6MTc3Nzc3NjAwMCwid2Fybl9kYXlzIjozMCwiZ3JhY2VfZGF5cyI6MTQsIm1heF9tYWpvciI6Mn0.AI8RfJz68gotqzo2c24q_twrrdFek1uGj_rXRdYPo6XbeS6xaWoivrAeh02iNHE2PvjoGhrY8RGJtC9YKWgyDg";

    private const string TestPubHex =
        "8f01c5a91aba286367b000935dd2ce10867ff249b80574bc9100531fbce6ff76";

    private const string TrustedManifestPubHex =
        "f4dfce6d88a17f69a48ec0c3af447e2a5de378e5e4b6018d02eca34b65dcb62e";

    private const string ValidManifestJson =
        """{"token":"FBMINT1.eyJ2IjoxLCJwcm9kdWN0IjoiZmJtY3AtdyIsInZlcnNpb24iOiIzLjAuMSIsImtpZCI6InVuaXQtMDEiLCJpYXQiOjE3NzAwMDAwMDAsImZpbGVzIjp7ImZibWNwLmRsbCI6eyJzaGE1MTIiOiJWSnJuVVRyV3h3bnhrcVlFU21OWnItcm1HdnJUN1dQcmI4SG1CLWVsbl9mZXltV2JzVi1Wb2ZxRDVtZ1QtMEtMRTVyekVrckF2T3JMeUE3WDZlSFZ3ZyIsInNpemUiOjE0fX19._ObW3q0hiM3hZykxFymWDx3PlLUtsVDsgPHOc9XHjiR6bEv1qCJmj_XJ0Zw94mPUnnouX9QAIeMpTaMiwS5eAg","kid":"unit-01"}""";

    [Fact]
    public void MaskedKeyVault_matches_production_keys()
    {
        IReadOnlyDictionary<string, byte[]> masked = MaskedKeyVault.GetKeys();
        IReadOnlyDictionary<string, byte[]> direct = ProductionLicensePublicKeys.Keys;
        Assert.Equal(direct.Count, masked.Count);
        foreach ((string kid, byte[] key) in direct)
        {
            Assert.True(masked.TryGetValue(kid, out byte[]? actual));
            Assert.Equal(key, actual);
        }
    }

    [Fact]
    public void Usable_license_receives_valid_runtime_proof()
    {
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["test-01"] = Convert.FromHexString(TestPubHex),
        };
        LicenseVerificationResult res = LicenseVerifier.Verify(
            ValidTimedVector,
            "fbmcp-w",
            currentMajor: 2,
            keys,
            nowUnix: 1770000000,
            buildEpochUnix: 1769000000);

        Assert.True(res.IsUsable);
        Assert.NotNull(res.Proof);
        Assert.True(RuntimeSeal.VerifyProof(res.Proof, res));
        Assert.True(EntitlementPolicy.Evaluate(res).CommercialTier);

        var forged = new LicenseVerificationResult(LicenseState.Valid, true, res.Payload! with { Jti = "tampered" }, "ok")
        {
            Proof = res.Proof,
        };
        Assert.False(RuntimeSeal.VerifyProof(forged.Proof, forged));
    }

    [Fact]
    public void StartupIntegrity_verifies_pinned_key_and_rejects_untrusted_or_tamper()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"fbmcp-w-int-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string binPath = Path.Combine(tmp, "fbmcp.dll");
            string manifestPath = Path.Combine(tmp, "integrity.json");
            File.WriteAllBytes(binPath, "binary-payload"u8.ToArray());

            var trusted = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["unit-01"] = Convert.FromHexString(TrustedManifestPubHex),
            };
            File.WriteAllText(manifestPath, ValidManifestJson);

            StartupIntegrity.VerifyDirectory(tmp, "fbmcp-w", trusted);

            var wrongKey = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["unit-01"] = Convert.FromHexString(TestPubHex),
            };
            Assert.Throws<InvalidOperationException>(() => StartupIntegrity.VerifyDirectory(tmp, "fbmcp-w", wrongKey));

            File.WriteAllBytes(binPath, "tampered-payload"u8.ToArray());
            Assert.Throws<InvalidOperationException>(() => StartupIntegrity.VerifyDirectory(tmp, "fbmcp-w", trusted));

            File.Delete(manifestPath);
            Assert.Throws<InvalidOperationException>(() => StartupIntegrity.VerifyDirectory(tmp, "fbmcp-w", trusted));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }
}
