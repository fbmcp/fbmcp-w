// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Native;

namespace Fbmcp.Native.Tests;

/// <summary>Paths of the repo, the sibling repos and their test data.</summary>
internal static class TestPaths
{
    public static string RepoRoot { get; } = FindRepoRoot();

    /// <summary>The folder with ../fbme, ../fbmp and ../fbmdr. FBMCP_SRC overrides it.</summary>
    public static string Src { get; } =
        Environment.GetEnvironmentVariable("FBMCP_SRC") is { Length: > 0 } src
            ? Path.GetFullPath(src)
            : Path.GetFullPath(Path.Combine(RepoRoot, ".."));

    public static string FbmeTestData => Path.Combine(Src, "fbme", "testdata");

    public static string Zip(string name) => Path.Combine(FbmeTestData, "zip", name);

    public static string Cab(string name) => Path.Combine(FbmeTestData, "cab", name);

    public static string NativeDir =>
        Path.Combine(AppContext.BaseDirectory, "runtimes", NativeLibraries.RuntimeIdentifier, "native");

    /// <summary>A new empty folder, deleted when disposed.</summary>
    public static TempDir NewTempDir() => new();

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "fbmcp-w.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("fbmcp-w.slnx not found above " + AppContext.BaseDirectory);
    }
}

internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fbmcp-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp files are harmless.
        }
    }
}
