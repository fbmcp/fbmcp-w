// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Fbmcp.Tests;

/// <summary>
/// Real licenses for the tests. No build trusts fbmcp-l's test keys, so the tests that need a usable license
/// use a real one: the environment variable (CI: a GitHub secret), else fbmcp-l's issued CI license next to
/// this checkout (../fbmcp-l/&lt;product&gt;/issued/fbmcp-ci.lic).
/// </summary>
internal static class TestLicenseBootstrap
{
#pragma warning disable CA2255 // Test assembly bootstrapper sets test-only license tokens once per test process.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        SetIfUnset("FBME_LICENSE", "fbme");
        SetIfUnset("FBMP_LICENSE", "fbmp");
        SetIfUnset("FBMCP_W_LICENSE", "fbmcp-w");
        SetIfUnset("FBMDR_LICENSE", "fbmdr");
        SetIfUnset("FBMA_LICENSE", "fbma");
        SetIfUnset("FBMQ_LICENSE", "fbmq");
    }

    /// <summary>A real, usable license for <paramref name="product"/> (fbme, fbmp, fbma, fbmq, fbmdr or fbmcp-w).</summary>
    internal static string RealLicense(string product) =>
        Environment.GetEnvironmentVariable(EnvVar(product)) is { Length: > 0 } token
            ? token.Trim()
            : FindIssuedLicense(product) ?? throw new InvalidOperationException(
                $"No real {product} license: set {EnvVar(product)} or issue ../fbmcp-l/{product}/issued/fbmcp-ci.lic.");

    /// <summary>A real license for <paramref name="product"/> that expired in January 2026 (tests/TestVectors).</summary>
    internal static string ExpiredLicense(string product)
    {
        string local = Path.Combine(AppContext.BaseDirectory, "TestVectors", $"{product}.expired.lic");
        return File.ReadAllText(File.Exists(local) ? local : FindVectorFile($"{product}.expired.lic")!).Trim();
    }

    private static string EnvVar(string product) => product switch
    {
        "fbme" => "FBME_LICENSE",
        "fbmp" => "FBMP_LICENSE",
        "fbmcp-w" => "FBMCP_W_LICENSE",
        "fbmdr" => "FBMDR_LICENSE",
        "fbma" => "FBMA_LICENSE",
        "fbmq" => "FBMQ_LICENSE",
        _ => throw new ArgumentOutOfRangeException(nameof(product), product, "Unknown product."),
    };

    private static void SetIfUnset(string envVar, string product)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(envVar)))
        {
            return;
        }
        string? token = FindIssuedLicense(product);
        if (token is null)
        {
            return;
        }
        Environment.SetEnvironmentVariable(envVar, token);
        if (!OperatingSystem.IsWindows())
        {
            _ = SetEnvUnix(envVar, token, overwrite: 0);
        }
    }

    /// <summary>../fbmcp-l/&lt;product&gt;/issued/fbmcp-ci.lic, searched upwards from the test output folder.</summary>
    private static string? FindIssuedLicense(string product)
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "fbmcp-l", product, "issued", "fbmcp-ci.lic");
            if (File.Exists(candidate)) return File.ReadAllText(candidate).Trim();
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    internal static string? FindVectorFile(string fileName)
    {
        string local = Path.Combine(AppContext.BaseDirectory, "TestVectors", fileName);
        if (File.Exists(local)) return local;

        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "tests", "TestVectors", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    // .NET keeps its own copy of the environment on Unix, so native getenv() in fbme/fbmp
    // does not see Environment.SetEnvironmentVariable. Write to the C environment too.
    private static int SetEnvUnix(string name, string value, int overwrite) =>
        setenv(NullTerminatedUtf8(name), NullTerminatedUtf8(value), overwrite);

    private static byte[] NullTerminatedUtf8(string s) => System.Text.Encoding.UTF8.GetBytes(s + "\0");

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
#pragma warning disable SA1300, IDE1006 // Keep the C symbol name.
    private static extern int setenv(byte[] name, byte[] value, int overwrite);
#pragma warning restore SA1300, IDE1006
}
