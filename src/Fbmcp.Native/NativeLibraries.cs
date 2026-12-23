// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Fbmcp.Native;

/// <summary>
/// Where to find the native libraries. Each value is a file or a folder.
/// A null value means the default: <c>runtimes/&lt;rid&gt;/native/</c> next to the app, then the app folder.
/// </summary>
/// <param name="CheckVersions">Refuse libraries that report other versions than the ones fbmcp-w was built and tested with.</param>
public sealed record NativeLibraryPaths(
    string? Fbme = null, string? Fbmp = null, string? Fbmdr = null, bool CheckVersions = true, string? Fbma = null, string? Fbmq = null);

/// <summary>The versions of the native libraries. <c>Fbma</c> and <c>Fbmq</c> are set only in the versions recorded at build time.</summary>
public sealed record NativeVersions(string Fbme, string Fbmp, string Fbmdr, string FbmdrFeatures, string Fbma = "", string Fbmq = "");

/// <summary>
/// Finds and loads fbme, fbmp and fbmdr, and checks their versions. Call <see cref="Initialize"/> once at startup to
/// use paths from the config. fbma and fbmq are loaded by <see cref="LoadSource"/> when a source needs them: they link
/// database and HTTP client libraries that a machine that only reads files may not have. The bindings live in the library repos (under bindings/csharp);
/// Initialize points each one at the file it loaded. Without that call each binding finds its library in
/// <c>runtimes/&lt;rid&gt;/native/</c> on first use, and no version is checked.
/// </summary>
public static class NativeLibraries
{
    internal const string FbmeName = "fbme";
    internal const string FbmpName = "fbmp";
    internal const string FbmdrName = "fbmdr";
    /// <summary>The library that reads APIs.</summary>
    public const string FbmaName = "fbma";

    /// <summary>The library that reads databases.</summary>
    public const string FbmqName = "fbmq";

    private static readonly object Gate = new();
    private static NativeLibraryPaths? _paths;
    private static string? _failure;
    private static readonly Dictionary<string, (string Version, string? Failure)> Sources = new(StringComparer.Ordinal);

    static NativeLibraries()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeLibraries).Assembly, Resolve);
    }

    /// <summary>The runtime identifier used for the <c>runtimes/&lt;rid&gt;/native/</c> folder.</summary>
    public static string RuntimeIdentifier { get; } = GetRuntimeIdentifier();

    /// <summary>
    /// Sets where the libraries are and loads them. Calling it again with the same paths does nothing.
    /// Calling it with other paths after the libraries are loaded throws, because a loaded library
    /// cannot be replaced in a running process.
    /// </summary>
    public static void Initialize(NativeLibraryPaths? paths = null)
    {
        paths ??= new NativeLibraryPaths();
        lock (Gate)
        {
            if (_failure is not null)
            {
                throw new InvalidOperationException(_failure);
            }
            if (_paths is not null)
            {
                if (_paths != paths)
                {
                    throw new InvalidOperationException(
                        "The native libraries are already loaded from other paths. Initialize must be called once, before first use.");
                }
                return;
            }

            (nint fbme, string fbmePath) = Load(FbmeName, paths.Fbme);
            (nint fbmp, string fbmpPath) = Load(FbmpName, paths.Fbmp);
            (nint fbmdr, string fbmdrPath) = Load(FbmdrName, paths.Fbmdr);

            // Each binding (in its library's repo) has its own resolver, which reads its variable on
            // first use. Loading the same file again gives the handle loaded here.
            Environment.SetEnvironmentVariable(global::Fbme.FbmeLibrary.EnvironmentVariable, fbmePath);
            Environment.SetEnvironmentVariable(global::Fbmp.FbmpLibrary.EnvironmentVariable, fbmpPath);
            Environment.SetEnvironmentVariable("FBMDR_LIBRARY", fbmdrPath);
            _paths = paths;

            if (paths.CheckVersions && ExpectedVersions() is { } expected)
            {
                // Straight from the handles, before any binding class is used.
                var actual = new NativeVersions(
                    ReadVersion(fbme, "fbme_version"), ReadVersion(fbmp, "fbmp_version"), ReadVersion(fbmdr, "fbmdr_version"), "");
                if (CompareVersions(expected, actual) is { } mismatch)
                {
                    // The libraries stay loaded (they cannot be unloaded safely), so every later use fails too.
                    _failure = mismatch;
                    throw new InvalidOperationException(mismatch);
                }
            }

            if (VerifyNativeAttestation(fbme, FbmeName, "fbme_attest", ReadVersion(fbme, "fbme_version")) is { } fbmeAttestErr)
            {
                _failure = fbmeAttestErr;
                throw new InvalidOperationException(fbmeAttestErr);
            }
            if (VerifyNativeAttestation(fbmp, FbmpName, "fbmp_attest", ReadVersion(fbmp, "fbmp_version")) is { } fbmpAttestErr)
            {
                _failure = fbmpAttestErr;
                throw new InvalidOperationException(fbmpAttestErr);
            }
            if (VerifyNativeAttestation(fbmdr, FbmdrName, "fbmdr_attest", ReadVersion(fbmdr, "fbmdr_version")) is { } fbmdrAttestErr)
            {
                _failure = fbmdrAttestErr;
                throw new InvalidOperationException(fbmdrAttestErr);
            }
        }
    }

    /// <summary>
    /// Loads <see cref="FbmaName"/> or <see cref="FbmqName"/>, checked like the others, and returns its version. Call it before
    /// the library's binding is used; after the first time it does nothing.
    /// </summary>
    /// <exception cref="DllNotFoundException">The library, or one it links, is not on this machine. A later call tries again.</exception>
    /// <exception cref="InvalidOperationException">It is not the library fbmcp-w was built with. Every later call fails too.</exception>
    public static string LoadSource(string name)
    {
        EnsureInitialized();
        lock (Gate)
        {
            if (_failure is not null)
            {
                throw new InvalidOperationException(_failure);
            }
            if (!Sources.TryGetValue(name, out (string Version, string? Failure) source))
            {
                bool api = name == FbmaName;
                (nint handle, string path) = Load(name, api ? _paths!.Fbma : _paths!.Fbmq);
                Environment.SetEnvironmentVariable(
                    api ? global::Fbma.FbmaLibrary.EnvironmentVariable : global::Fbmq.FbmqLibrary.EnvironmentVariable, path);
                string version = ReadVersion(handle, $"{name}_version");
                string? failure = null;
                if (_paths.CheckVersions && ExpectedVersions() is { } expected)
                {
                    string wanted = api ? expected.Fbma : expected.Fbmq;
                    failure = wanted == version ? null : Mismatch([$"{name} {version} (expected {wanted})"]);
                }
                failure ??= VerifyNativeAttestation(handle, name, $"{name}_attest", version);
                source = (version, failure);
                Sources[name] = source;
            }
            return source.Failure is null ? source.Version : throw new InvalidOperationException(source.Failure);
        }
    }

    private static unsafe string? VerifyNativeAttestation(nint library, string libName, string symbol, string version)
    {
        if (!NativeLibrary.TryGetExport(library, symbol, out nint addr))
        {
            return $"Native library '{libName}' is missing required attestation export '{symbol}'.";
        }

        var fn = (delegate* unmanaged[Cdecl]<byte*, byte*, int>)addr;
        byte[] mac1 = new byte[64];
        fixed (byte* pMac1 = mac1)
        {
            if (fn(null, pMac1) == 0)
            {
                return $"Native attestation probe for '{libName}' unexpectedly accepted a null nonce.";
            }
        }

        byte[] nonce1 = new byte[32];
        byte[] nonce2 = new byte[32];
        RandomNumberGenerator.Fill(nonce1);
        RandomNumberGenerator.Fill(nonce2);
        if (CryptographicOperations.FixedTimeEquals(nonce1, nonce2))
        {
            nonce2[0] ^= 0xff;
        }

        byte[] mac2 = new byte[64];
        byte[] mac1Repeat = new byte[64];
        fixed (byte* pN1 = nonce1)
        fixed (byte* pN2 = nonce2)
        fixed (byte* pM1 = mac1)
        fixed (byte* pM2 = mac2)
        fixed (byte* pM1r = mac1Repeat)
        {
            if (fn(pN1, pM1) != 0 || fn(pN2, pM2) != 0 || fn(pN1, pM1r) != 0)
            {
                return $"Native attestation call failed for '{libName}'.";
            }
        }

        if (CryptographicOperations.FixedTimeEquals(mac1, mac2) ||
            !CryptographicOperations.FixedTimeEquals(mac1, mac1Repeat))
        {
            return $"Native attestation output failed consistency check for '{libName}'.";
        }

        if (NativeKeyVault.TryGetPrimaryKey(libName, out byte[] expectedKey))
        {
            byte[] tag = Encoding.UTF8.GetBytes($"FBMATTEST1|{libName}|{version}|");
            byte[] input = new byte[tag.Length + nonce1.Length + expectedKey.Length];
            tag.CopyTo(input, 0);
            nonce1.CopyTo(input, tag.Length);
            expectedKey.CopyTo(input, tag.Length + nonce1.Length);
            byte[] expectedMac = SHA512.HashData(input);
            if (!CryptographicOperations.FixedTimeEquals(mac1, expectedMac))
            {
                return $"Native attestation key binding mismatch for '{libName}'.";
            }
        }

        return null;
    }

    private static unsafe string ReadVersion(nint library, string symbol)
    {
        var fn = (delegate* unmanaged<byte*>)NativeLibrary.GetExport(library, symbol);
        return Marshal.PtrToStringUTF8((nint)fn()) ?? "";
    }

    /// <summary>
    /// The versions scripts/build-native.sh recorded for this platform when fbmcp-w was built,
    /// or null if the build had none (then nothing is checked).
    /// </summary>
    public static NativeVersions? ExpectedVersions()
    {
        // MSBuild names the resource after the folder, with a backslash on Windows (win-x64\versions.json).
        System.Reflection.Assembly assembly = typeof(NativeLibraries).Assembly;
        string wanted = $"native-versions/{RuntimeIdentifier}/versions.json";
        string? name = assembly.GetManifestResourceNames().FirstOrDefault(n => n.Replace('\\', '/') == wanted);
        using Stream? s = name is null ? null : assembly.GetManifestResourceStream(name);
        if (s is null) return null;
        using var doc = System.Text.Json.JsonDocument.Parse(s);
        System.Text.Json.JsonElement root = doc.RootElement;
        return new NativeVersions(
            root.GetProperty("fbme").GetString() ?? "", root.GetProperty("fbmp").GetString() ?? "",
            root.GetProperty("fbmdr").GetString() ?? "", "",
            root.GetProperty("fbma").GetString() ?? "", root.GetProperty("fbmq").GetString() ?? "");
    }

    /// <summary>A message naming every library whose version differs, or null if they all match.</summary>
    internal static string? CompareVersions(NativeVersions expected, NativeVersions actual)
    {
        var diffs = new List<string>();
        if (expected.Fbme != actual.Fbme) diffs.Add($"fbme {actual.Fbme} (expected {expected.Fbme})");
        if (expected.Fbmp != actual.Fbmp) diffs.Add($"fbmp {actual.Fbmp} (expected {expected.Fbmp})");
        if (expected.Fbmdr != actual.Fbmdr) diffs.Add($"fbmdr {actual.Fbmdr} (expected {expected.Fbmdr})");
        return diffs.Count == 0 ? null : Mismatch(diffs);
    }

    private static string Mismatch(List<string> diffs) =>
              $"The native libraries are not the ones fbmcp-w was built with: {string.Join(", ", diffs)}. " +
              "Rebuild fbmcp-w against them (scripts/build-native.sh, then dotnet build and dotnet test), " +
              "or set native.checkVersions to false at your own risk.";

    /// <summary>Loads the libraries with the default paths if <see cref="Initialize"/> was not called.</summary>
    internal static void EnsureInitialized()
    {
        if (Volatile.Read(ref _paths) is null)
        {
            Initialize();
        }
    }

    /// <summary>Reads the version of fbme, fbmp and fbmdr. Loads them first if needed.</summary>
    public static NativeVersions GetVersions()
    {
        EnsureInitialized();
        return new NativeVersions(
            global::Fbme.FbmeContext.Version,
            global::Fbmp.FbmpContext.Version,
            Fbmdr.FbmdrContext.Version,
            Fbmdr.FbmdrContext.Features);
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        // The fbm libraries are found by their bindings' own resolvers; only zstd is found here.
        return name == Zstd.Library ? Zstd.Load(assembly, searchPath) : 0;
    }

    private static (nint Handle, string Path) Load(string name, string? configured)
    {
        string path = Find(name, configured);
        try
        {
            return (NativeLibrary.Load(path), path);
        }
        catch (DllNotFoundException ex)
        {
            // The system's reason names the missing library when it is one that this library links.
            throw new DllNotFoundException($"Cannot load {name} from '{path}': {ex.Message}", ex);
        }
    }

    /// <summary>Turns a configured file or folder, or the defaults, into the library's file path.</summary>
    internal static string Find(string name, string? configured)
    {
        string file = FileName(name);
        if (!string.IsNullOrEmpty(configured))
        {
            string full = Path.GetFullPath(configured);
            string candidate = Directory.Exists(full) ? Path.Combine(full, file) : full;
            if (!File.Exists(candidate))
            {
                throw new DllNotFoundException($"{name}: '{candidate}' does not exist.");
            }
            return candidate;
        }

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "runtimes", RuntimeIdentifier, "native", file),
            Path.Combine(baseDir, file),
        ];
        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                return c;
            }
        }
        throw new DllNotFoundException(
            $"{name}: not found. Looked in: {string.Join(", ", candidates)}. Run scripts/build-native.sh, or set its path in the config.");
    }

    internal static string FileName(string name) =>
        OperatingSystem.IsWindows() ? $"{name}.dll"
        : OperatingSystem.IsMacOS() ? $"lib{name}.dylib"
        : $"lib{name}.so";

    private static string GetRuntimeIdentifier()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture other => other.ToString().ToLowerInvariant(),
        };
        return $"{os}-{arch}";
    }
}
