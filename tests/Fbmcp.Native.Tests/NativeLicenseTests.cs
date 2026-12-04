// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmdr;
using Fbme;
using Fbmp;
using Fbmcp.Tests;

namespace Fbmcp.Native.Tests;

public class NativeLicenseTests
{
    [Fact]
    public void Fbme_and_fbmp_contexts_report_and_enforce_licenses()
    {
        // Real licenses: the libraries trust only fbmcp-l's real keys.
        string fbmeValid = TestLicenseBootstrap.RealLicense("fbme");
        string fbmeExpired = TestLicenseBootstrap.ExpiredLicense("fbme");
        string fbmpValid = TestLicenseBootstrap.RealLicense("fbmp");
        string fbmpExpired = TestLicenseBootstrap.ExpiredLicense("fbmp");

        FbmeLicenseInfo fbmeCheck = FbmeContext.VerifyLicense(fbmeValid);
        Assert.True(fbmeCheck.Usable);
        Assert.NotEmpty(fbmeCheck.Customer);

        FbmpLicenseInfo fbmpCheck = FbmpContext.VerifyLicense(fbmpValid);
        Assert.True(fbmpCheck.Usable);
        Assert.NotEmpty(fbmpCheck.Customer);

        using (var fbmeBad = new FbmeContext(null, licenseText: fbmeExpired))
        {
            FbmeLicenseInfo info = fbmeBad.GetLicenseInfo();
            Assert.False(info.Usable);
            Assert.Equal(FbmeLicenseState.Expired, info.State);
            var ex = Assert.Throws<FbmeException>(() => fbmeBad.Extract(new FbmeRequest { Archives = ["a.zip"] }));
            Assert.Equal(FbmeStatus.LicenseExpired, ex.Status);
        }

        using (var fbmpBad = new FbmpContext(null, licenseText: fbmpExpired))
        {
            FbmpLicenseInfo info = fbmpBad.GetLicenseInfo();
            Assert.False(info.Usable);
            Assert.Equal(FbmpLicenseState.Expired, info.State);
            var ex = Assert.Throws<FbmpException>(() => new FbmpSession(fbmpBad, "lines"));
            Assert.Equal(FbmpStatus.LicenseExpired, ex.Status);
        }

        // Cross-module isolation: fbme rejects fbmp's license and vice versa.
        using (var fbmeCross = new FbmeContext(null, licenseText: fbmpValid))
        {
            Assert.False(fbmeCross.GetLicenseInfo().Usable);
            Assert.Equal(FbmeLicenseState.InvalidSignature, fbmeCross.GetLicenseInfo().State);
        }

        using (var fbmpCross = new FbmpContext(null, licenseText: fbmeValid))
        {
            Assert.False(fbmpCross.GetLicenseInfo().Usable);
            Assert.Equal(FbmpLicenseState.InvalidSignature, fbmpCross.GetLicenseInfo().State);
        }
    }

    [Fact]
    public void Fbmdr_contexts_report_and_enforce_licenses()
    {
        string valid = TestLicenseBootstrap.RealLicense("fbmdr");
        string expired = TestLicenseBootstrap.ExpiredLicense("fbmdr");
        const string config = """{"input":{"fields":[{"name":"x"}]},"reporters":[{"type":"null"}]}""";

        FbmdrLicenseInfo check = FbmdrContext.VerifyLicense(valid);
        Assert.True(check.Usable);
        Assert.NotEmpty(check.Customer);

        using var ctx = FbmdrContext.FromConfig(config);
        FbmdrLicenseInfo bad = ctx.SetLicense(null, expired);
        Assert.False(bad.Usable);
        Assert.Equal(FbmdrLicenseState.Expired, bad.State);
        var ex = Assert.Throws<FbmdrException>(() => ctx.ReportBuffer("""{"x":"1"}"""u8));
        Assert.Equal(Status.LicenseExpired, ex.Status);

        // Cross-module isolation: fbmdr rejects fbmp's license.
        Assert.Equal(FbmdrLicenseState.InvalidSignature, ctx.SetLicense(null, TestLicenseBootstrap.RealLicense("fbmp")).State);

        Assert.True(ctx.SetLicense(null, valid).Usable);
        Assert.Equal(1UL, ctx.ReportBuffer("""{"x":"1"}"""u8).RowsOut);
    }
}
