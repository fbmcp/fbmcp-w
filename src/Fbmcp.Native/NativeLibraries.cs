// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Runtime.InteropServices;

namespace Fbmcp.Native;

/// <summary>
/// Where to find the native libraries. Each value is a file or a folder.
/// A null value means the default: <c>runtimes/&lt;rid&gt;/native/</c> next to the app, then the app folder.
/// </summary>
/// <param name="CheckVersions">Refuse libraries that report other versions than the ones fbmcp-w was built and tested with.</param>
public sealed record NativeLibraryPaths(string? Fbme = null, string? Fbmp = null, string? Fbmdr = null, bool CheckVersions = true);

/// <summary>The versions of the loaded native libraries.</summary>
public sealed record NativeVersions(string Fbme, string Fbmp, string Fbmdr, string FbmdrFeatures);

/// <summary>
/// Finds and loads fbme, fbmp and fbmdr, and checks their versions. Call <see cref="Initialize"/> once at startup to
/// use paths from the config. The bindings live in the library repos (fbme, fbmp and fbmdr, under bindings/csharp);
/// Initialize points each one at the file it loaded. Without that call each binding finds its library in
/// <c>runtimes/&lt;rid&gt;/native/</c> on first use, and no version is checked.
/// </summary>
public static class NativeLibraries
{
    internal const string FbmeName = "fbme";
    internal const string FbmpName = "fbmp";
    internal const string FbmdrName = "fbmdr";

    private static readonly object Gate = new();
    private static NativeLibraryPaths? _paths;
    private static string? _failure;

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

            // Each binding (in the fbme, fbmp and fbmdr repos) has its own resolver, which reads its variable on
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
        }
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
            root.GetProperty("fbmdr").GetString() ?? "", "");
    }

    /// <summary>A message naming every library whose version differs, or null if they all match.</summary>
    internal static string? CompareVersions(NativeVersions expected, NativeVersions actual)
    {
        var diffs = new List<string>();
        if (expected.Fbme != actual.Fbme) diffs.Add($"fbme {actual.Fbme} (expected {expected.Fbme})");
        if (expected.Fbmp != actual.Fbmp) diffs.Add($"fbmp {actual.Fbmp} (expected {expected.Fbmp})");
        if (expected.Fbmdr != actual.Fbmdr) diffs.Add($"fbmdr {actual.Fbmdr} (expected {expected.Fbmdr})");
        return diffs.Count == 0 ? null
            : $"The native libraries are not the ones fbmcp-w was built with: {string.Join(", ", diffs)}. " +
              "Rebuild fbmcp-w against them (scripts/build-native.sh, then dotnet build and dotnet test), " +
              "or set native.checkVersions to false at your own risk.";
    }

    /// <summary>Loads the libraries with the default paths if <see cref="Initialize"/> was not called.</summary>
    internal static void EnsureInitialized()
    {
        if (Volatile.Read(ref _paths) is null)
        {
            Initialize();
        }
    }

    /// <summary>Reads the version of each library. Loads them first if needed.</summary>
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
        // fbme, fbmp and fbmdr are found by their bindings' own resolvers; only zstd is found here.
        return name == Zstd.Library ? Zstd.Load(assembly, searchPath) : 0;
    }

    private static (nint Handle, string Path) Load(string name, string? configured)
    {
        string path = Find(name, configured);
        if (!NativeLibrary.TryLoad(path, out nint handle))
        {
            throw new DllNotFoundException($"Cannot load {name} from '{path}'.");
        }
        return (handle, path);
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
