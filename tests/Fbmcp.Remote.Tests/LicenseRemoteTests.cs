// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Licensing;
using Fbmcp.Config.Validation;

namespace Fbmcp.Remote.Tests;

public sealed class LicenseRemoteTests : IDisposable
{
    private readonly RemoteFixture _fx = new();
    private readonly HttpRemoteApi _client;

    public LicenseRemoteTests()
    {
        _client = _fx.Client();
        _fx.WriteLocal(RemoteFixture.Workflow());
    }

    public void Dispose()
    {
        _client.Dispose();
        _fx.Dispose();
    }

    [Fact]
    public async Task Agent_reports_licenses_on_register_and_stops_when_license_expires()
    {
        bool usable = true;
        using var agent = new AgentService(new AgentContext
        {
            Instance = _fx.Instance(),
            Api = _client,
            Trail = _fx.Trail(),
            Environment = _fx.Env,
            NativeCheck = wf => NativeValidator.ValidateWorkflow(wf),
            Options = new AgentOptions
            {
                PollWaitSeconds = 0,
                IdleDelay = TimeSpan.FromMilliseconds(15),
                ErrorDelay = TimeSpan.FromMilliseconds(15),
                MaxErrorDelay = TimeSpan.FromMilliseconds(50),
                SyncInterval = TimeSpan.FromHours(1),
                AuditShipInterval = TimeSpan.FromHours(1),
                EventFlushInterval = TimeSpan.FromMilliseconds(20),
            },
            GetLicenses = () => new AgentLicensesDto
            {
                FbmcpW = new ModuleLicenseDto { Product = "fbmcp-w", State = "Valid", Usable = true },
                Fbme = new ModuleLicenseDto { Product = "fbme", State = "Valid", Usable = true },
                Fbmp = new ModuleLicenseDto { Product = "fbmp", State = "ExpiringSoon", Usable = true, ExpiringSoon = true },
            },
            CheckWorkerLicense = () =>
            {
                if (usable)
                {
                    usable = false; // Expire on second poll.
                    return new LicenseVerificationResult(LicenseState.Valid, true, null, "ok");
                }
                return new LicenseVerificationResult(LicenseState.Expired, false, null, "expired");
            },
        });

        await Assert.ThrowsAsync<LicenseRejectedException>(() => agent.RunAsync(CancellationToken.None));

        Assert.Single(_fx.Api.Registrations);
        Assert.NotNull(_fx.Api.Registrations[0].Licenses);
        Assert.Equal("Valid", _fx.Api.Registrations[0].Licenses!.FbmcpW!.State);
        Assert.True(_fx.Api.Registrations[0].Licenses!.Fbmp!.ExpiringSoon);
        Assert.Contains("license.rejected", _fx.AuditTypes());
        _fx.AssertAuditVerifies();
    }
}
