// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Fbmcp.Config.Licensing;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Tests;

namespace Fbmcp.Config.Tests;

public sealed class LicenseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fbmcp-lic-tests-{Guid.NewGuid():N}");

    public LicenseTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
        "",
        "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b")]
    [InlineData(
        "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c",
        "72",
        "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00")]
    [InlineData(
        "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025",
        "af82",
        "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a")]
    public void Ed25519_matches_rfc8032_vectors(string pubHex, string msgHex, string sigHex)
    {
        byte[] pub = Convert.FromHexString(pubHex);
        byte[] msg = Convert.FromHexString(msgHex);
        byte[] sig = Convert.FromHexString(sigHex);
        Assert.True(Ed25519Verifier.Verify(msg, sig, pub));

        byte[] bad = (byte[])sig.Clone();
        bad[0] ^= 1;
        Assert.False(Ed25519Verifier.Verify(msg, bad, pub));
    }

    [Fact]
    public void Verifier_matches_all_golden_vectors()
    {
        string path = TestLicenseBootstrap.FindVectorFile("fbmcp-w.vectors.json")!;
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement root = doc.RootElement;

        string product = root.GetProperty("product").GetString()!;
        int currentMajor = root.GetProperty("currentMajor").GetInt32();
        long nowUnix = root.GetProperty("nowUnix").GetInt64();
        long buildEpoch = root.GetProperty("buildEpochUnix").GetInt64();
        string testKid = root.GetProperty("testKid").GetString()!;
        byte[] testPub = Convert.FromHexString(root.GetProperty("testPublicKeyHex").GetString()!);

        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [testKid] = testPub };
        var revoked = root.GetProperty("revokedJtis").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);

        int count = 0;
        foreach (JsonElement c in root.GetProperty("cases").EnumerateArray())
        {
            string name = c.GetProperty("name").GetString()!;
            string token = c.GetProperty("token").GetString()!;
            LicenseState expected = Enum.Parse<LicenseState>(c.GetProperty("expectedState").GetString()!);
            int major = c.TryGetProperty("currentMajorOverride", out JsonElement m) && m.ValueKind == JsonValueKind.Number
                ? m.GetInt32() : currentMajor;
            long now = c.TryGetProperty("nowUnixOverride", out JsonElement n) && n.ValueKind == JsonValueKind.Number
                ? n.GetInt64() : nowUnix;

            LicenseVerificationResult res = LicenseVerifier.Verify(token, product, major, keys, now, buildEpoch, revoked);
            Assert.True(res.State == expected, $"{name}: expected {expected}, got {res.State} ({res.Reason})");
            count++;
        }
        Assert.True(count >= 17);
    }

    [Fact]
    public void Resolver_rejects_other_modules_supports_dir_and_high_water_mark()
    {
        string licDir = Path.Combine(_dir, "licenses");
        Directory.CreateDirectory(licDir);
        string wValid = ReadToken("fbmcp-w.vectors.json", "valid_perpetual");
        string fbmeValid = ReadToken("fbme.vectors.json", "valid_perpetual");

        string cfgPath = Path.Combine(_dir, "fbmcp.json");
        File.WriteAllText(cfgPath, """{ "schemaVersion": 1, "instanceId": "lic-test-01" }""");
        LoadedConfig<InstanceConfig> loaded = ConfigLoader.LoadInstance(cfgPath, new LoadOptions { Environment = new Dictionary<string, string> { ["FBMCP_W_LICENSE"] = "" } });

        // No file yet -> Missing.
        Assert.Equal(LicenseState.Missing, LicenseResolver.VerifyWorkerLicense(loaded, new Dictionary<string, string> { ["FBMCP_W_LICENSE"] = "" }).State);

        // Wrong module token -> InvalidSignature.
        File.WriteAllText(Path.Combine(licDir, "fbmcp-w.lic"), fbmeValid);
        Assert.Equal(LicenseState.InvalidSignature, LicenseResolver.VerifyWorkerLicense(loaded, new Dictionary<string, string> { ["FBMCP_W_LICENSE"] = "" }).State);

        // Hot-reload valid token from ./licenses/fbmcp-w.lic -> Valid.
        File.WriteAllText(Path.Combine(licDir, "fbmcp-w.lic"), wValid);
        Assert.True(LicenseResolver.VerifyWorkerLicense(loaded, new Dictionary<string, string> { ["FBMCP_W_LICENSE"] = "" }).IsUsable);

        // Audit high-water mark > now + 24h -> ClockSkew.
        long futureHighWater = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 200_000;
        Assert.Equal(LicenseState.ClockSkew,
            LicenseResolver.VerifyWorkerLicense(loaded, new Dictionary<string, string> { ["FBMCP_W_LICENSE"] = "" }, highWaterUnix: futureHighWater).State);
    }

    private static string ReadToken(string fileName, string caseName)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(TestLicenseBootstrap.FindVectorFile(fileName)!));
        foreach (JsonElement item in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            if (string.Equals(item.GetProperty("name").GetString(), caseName, StringComparison.Ordinal))
            {
                return item.GetProperty("token").GetString()!;
            }
        }
        throw new InvalidOperationException(caseName);
    }
}
