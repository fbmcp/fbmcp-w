// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Native.Tests;

public class NativeLibrariesTests
{
    [Fact]
    public void Loads_all_three_libraries_and_reads_their_versions()
    {
        NativeVersions v = NativeLibraries.GetVersions();

        Assert.Matches(@"^\d+\.\d+\.\d+", v.Fbme);
        Assert.Matches(@"^\d+\.\d+\.\d+", v.Fbmp);
        Assert.Matches(@"^\d+\.\d+\.\d+", v.Fbmdr);
        Assert.NotEmpty(v.FbmdrFeatures);
    }

    [Fact]
    public void Initialize_with_the_same_paths_twice_is_allowed()
    {
        NativeLibraries.Initialize();
        NativeLibraries.Initialize();
    }

    [Fact]
    public void Initialize_with_other_paths_after_loading_throws()
    {
        NativeLibraries.Initialize();
        Assert.Throws<InvalidOperationException>(
            () => NativeLibraries.Initialize(new NativeLibraryPaths(Fbme: TestPaths.NativeDir)));
    }

    [Fact]
    public void Find_accepts_a_folder_or_a_file()
    {
        string file = Path.Combine(TestPaths.NativeDir, NativeLibraries.FileName("fbme"));

        Assert.Equal(file, NativeLibraries.Find("fbme", TestPaths.NativeDir));
        Assert.Equal(file, NativeLibraries.Find("fbme", file));
    }

    [Fact]
    public void Find_reports_a_missing_library_with_its_path()
    {
        string missing = Path.Combine(Path.GetTempPath(), "no-such-dir-" + Guid.NewGuid().ToString("N"), NativeLibraries.FileName("fbme"));
        var ex = Assert.Throws<DllNotFoundException>(() => NativeLibraries.Find("fbme", missing));
        Assert.Contains(missing, ex.Message, StringComparison.Ordinal);
    }
}

public class NativeVersionTests
{
    [Fact]
    public void The_build_recorded_the_versions_of_the_loaded_libraries()
    {
        NativeVersions? expected = NativeLibraries.ExpectedVersions();
        Assert.NotNull(expected);
        NativeVersions actual = NativeLibraries.GetVersions();
        Assert.Null(NativeLibraries.CompareVersions(expected, actual));
        Assert.Equal(expected.Fbma, NativeLibraries.LoadSource(NativeLibraries.FbmaName));
        Assert.Equal(expected.Fbmq, NativeLibraries.LoadSource(NativeLibraries.FbmqName));
    }

    [Fact]
    public void A_version_mismatch_names_each_library()
    {
        var expected = new NativeVersions("1.0.0", "2.0.0", "3.0.0", "");
        var actual = new NativeVersions("1.0.0", "2.1.0", "3.0.1", "x");

        string? message = NativeLibraries.CompareVersions(expected, actual);

        Assert.NotNull(message);
        Assert.Contains("fbmp 2.1.0 (expected 2.0.0)", message, StringComparison.Ordinal);
        Assert.Contains("fbmdr 3.0.1 (expected 3.0.0)", message, StringComparison.Ordinal);
        Assert.DoesNotContain("fbme 1.0.0", message, StringComparison.Ordinal);
    }
}
