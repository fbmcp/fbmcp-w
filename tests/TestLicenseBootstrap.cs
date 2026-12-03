// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Fbmcp.Tests;

internal static class TestLicenseBootstrap
{
#pragma warning disable CA2255 // Test assembly bootstrapper sets test-only license tokens once per test process.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        SetIfUnset("FBME_LICENSE", "fbme.vectors.json");
        SetIfUnset("FBMP_LICENSE", "fbmp.vectors.json");
        SetIfUnset("FBMCP_W_LICENSE", "fbmcp-w.vectors.json");
    }

    private static void SetIfUnset(string envVar, string fileName)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(envVar)))
        {
            return;
        }
        string? path = FindVectorFile(fileName);
        if (path is null)
        {
            return;
        }
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (JsonElement item in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            if (string.Equals(item.GetProperty("name").GetString(), "valid_perpetual", StringComparison.Ordinal))
            {
                string? token = item.GetProperty("token").GetString();
                Environment.SetEnvironmentVariable(envVar, token);
                if (!OperatingSystem.IsWindows() && token is not null)
                {
                    _ = SetEnvUnix(envVar, token, overwrite: 0);
                }
                return;
            }
        }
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
