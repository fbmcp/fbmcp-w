// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Text.Json;
using Fbmcp.Audit;
using Fbmcp.Tests;

namespace Fbmcp.Cli.Tests;

public sealed class LicenseCliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fbmcp-lic-cli-{Guid.NewGuid():N}");

    public LicenseCliTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void License_status_and_verify_work_and_unlicensed_run_fails_with_code_4()
    {
        string licDir = Path.Combine(_root, "licenses");
        Directory.CreateDirectory(licDir);
        string workflowsDir = Path.Combine(_root, "workflows");
        Directory.CreateDirectory(workflowsDir);

        // Real licenses: no build trusts fbmcp-l's test keys.
        string wValid = TestLicenseBootstrap.RealLicense("fbmcp-w");
        string wExpired = TestLicenseBootstrap.ExpiredLicense("fbmcp-w");
        string fbmeValid = TestLicenseBootstrap.RealLicense("fbme");
        string fbmpValid = TestLicenseBootstrap.RealLicense("fbmp");
        string fbmdrValid = TestLicenseBootstrap.RealLicense("fbmdr");

        string cfgPath = Path.Combine(_root, "fbmcp.json");
        File.WriteAllText(cfgPath, """
        {
          "schemaVersion": 1,
          "instanceId": "lic-cli-01",
          "audit": { "hmacKey": "0123456789abcdef0123456789abcdef" }
        }
        """);
        File.WriteAllText(Path.Combine(workflowsDir, "lines.json"), """
        {
          "schemaVersion": 10,
          "id": "lines",
          "extract": { "kind": "zip", "match": { "extensions": [".log"] } },
          "parse": { "parser": "lines" },
          "report": { "reporters": [] }
        }
        """);

        string zipPath = Path.Combine(_root, "sample.zip");
        using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry e = zip.CreateEntry("app.log");
            using var sw = new StreamWriter(e.Open());
            sw.WriteLine("hello world");
        }

        // Explicitly block process env vars so missing license is tested cleanly.
        var noEnv = new Dictionary<string, string>
        {
            ["FBMCP_W_LICENSE"] = "",
            ["FBMCP_W_LICENSE_FILE"] = "",
            ["FBME_LICENSE"] = "",
            ["FBMP_LICENSE"] = "",
        };

        // 1. Missing license -> fbmcp run exits 4 and records license.rejected in audit trail.
        using (var o = new StringWriter())
        using (var err = new StringWriter())
        {
            int code = CliApp.Run(["run", "-w", "lines", "-a", zipPath, "--config", cfgPath], o, err, noEnv);
            Assert.Equal(ExitCodes.LicenseError, code);
            Assert.Contains("Missing", err.ToString(), StringComparison.Ordinal);
        }

        AuditVerification auditRes = AuditVerifier.Verify(
            Path.Combine(_root, "audit"),
            AuditTrail.KeyFrom("0123456789abcdef0123456789abcdef"));
        Assert.True(auditRes.Ok, auditRes.Problem?.ToString());

        // 2. Expired license -> fbmcp license verify returns 4.
        string expiredFile = Path.Combine(_root, "expired.lic");
        File.WriteAllText(expiredFile, wExpired);
        using (var o = new StringWriter())
        using (var err = new StringWriter())
        {
            int code = CliApp.Run(["license", "verify", expiredFile, "--product", "fbmcp-w"], o, err, noEnv);
            Assert.Equal(ExitCodes.LicenseError, code);
            Assert.Contains("Expired", o.ToString(), StringComparison.Ordinal);
        }

        // 3. Install valid licenses into ./licenses/ -> fbmcp license status --json returns 0 and usable=true for all 3.
        File.WriteAllText(Path.Combine(licDir, "fbmcp-w.lic"), wValid);
        File.WriteAllText(Path.Combine(licDir, "fbme.lic"), fbmeValid);
        File.WriteAllText(Path.Combine(licDir, "fbmp.lic"), fbmpValid);
        File.WriteAllText(Path.Combine(licDir, "fbmdr.lic"), fbmdrValid);

        using (var o = new StringWriter())
        using (var err = new StringWriter())
        {
            int code = CliApp.Run(["license", "status", "--json", "--config", cfgPath], o, err, noEnv);
            Assert.True(code == ExitCodes.Ok, err.ToString());
            using JsonDocument doc = JsonDocument.Parse(o.ToString());
            Assert.True(doc.RootElement.GetProperty("fbmcpW").GetProperty("usable").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("fbme").GetProperty("usable").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("fbmp").GetProperty("usable").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("fbmdr").GetProperty("usable").GetBoolean());
        }

        // 4. fbmdr's expired license -> fbmcp license verify --product fbmdr returns 4.
        string fbmdrExpired = Path.Combine(_root, "fbmdr-expired.lic");
        File.WriteAllText(fbmdrExpired, TestLicenseBootstrap.ExpiredLicense("fbmdr"));
        using (var o = new StringWriter())
        using (var err = new StringWriter())
        {
            int code = CliApp.Run(["license", "verify", fbmdrExpired, "--product", "fbmdr", "--config", cfgPath], o, err, noEnv);
            Assert.Equal(ExitCodes.LicenseError, code);
            Assert.Contains("Expired", o.ToString(), StringComparison.Ordinal);
        }
    }

}
