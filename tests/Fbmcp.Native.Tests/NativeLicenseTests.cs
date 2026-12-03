// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Fbmcp.Native.Fbme;
using Fbmcp.Native.Fbmp;
using Fbmcp.Tests;

namespace Fbmcp.Native.Tests;

public class NativeLicenseTests
{
    [Fact]
    public void Fbme_and_fbmp_contexts_report_and_enforce_licenses()
    {
        string fbmeValid = FindToken("fbme.vectors.json", "valid_perpetual");
        string fbmeExpired = FindToken("fbme.vectors.json", "expired_past_grace");
        string fbmpValid = FindToken("fbmp.vectors.json", "valid_perpetual");
        string fbmpExpired = FindToken("fbmp.vectors.json", "expired_past_grace");

        NativeLicenseInfo fbmeCheck = FbmeContext.VerifyLicense(fbmeValid);
        Assert.True(fbmeCheck.Usable);
        Assert.Equal("Golden Test Customer", fbmeCheck.Customer);

        NativeLicenseInfo fbmpCheck = FbmpContext.VerifyLicense(fbmpValid);
        Assert.True(fbmpCheck.Usable);
        Assert.Equal("Golden Test Customer", fbmpCheck.Customer);

        using (var fbmeBad = new FbmeContext(null, licenseText: fbmeExpired))
        {
            NativeLicenseInfo info = fbmeBad.GetLicenseInfo();
            Assert.False(info.Usable);
            Assert.Equal(NativeLicenseState.Expired, info.State);
            var ex = Assert.Throws<FbmeException>(() => fbmeBad.Extract(new FbmeRequest { Archives = ["a.zip"] }));
            Assert.Equal(FbmeStatus.LicenseExpired, ex.Status);
        }

        using (var fbmpBad = new FbmpContext(null, licenseText: fbmpExpired))
        {
            NativeLicenseInfo info = fbmpBad.GetLicenseInfo();
            Assert.False(info.Usable);
            Assert.Equal(NativeLicenseState.Expired, info.State);
            var ex = Assert.Throws<FbmpException>(() => new FbmpSession(fbmpBad, "lines"));
            Assert.Equal(FbmpStatus.LicenseExpired, ex.Status);
        }

        // Cross-module isolation: fbme rejects fbmp's license and vice versa.
        using (var fbmeCross = new FbmeContext(null, licenseText: fbmpValid))
        {
            Assert.False(fbmeCross.GetLicenseInfo().Usable);
            Assert.Equal(NativeLicenseState.InvalidSignature, fbmeCross.GetLicenseInfo().State);
        }

        using (var fbmpCross = new FbmpContext(null, licenseText: fbmeValid))
        {
            Assert.False(fbmpCross.GetLicenseInfo().Usable);
            Assert.Equal(NativeLicenseState.InvalidSignature, fbmpCross.GetLicenseInfo().State);
        }
    }

    private static string FindToken(string fileName, string caseName)
    {
        string path = TestLicenseBootstrap.FindVectorFile(fileName)!;
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (JsonElement item in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            if (string.Equals(item.GetProperty("name").GetString(), caseName, StringComparison.Ordinal))
            {
                return item.GetProperty("token").GetString()!;
            }
        }
        throw new InvalidOperationException($"Vector '{caseName}' not found in {fileName}.");
    }
}
