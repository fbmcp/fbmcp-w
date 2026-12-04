// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.IO.Compression;
using Fbme;

namespace Fbmcp.Native.Tests;

public sealed class FbmeTests : IDisposable
{
    private readonly FbmeContext _ctx = new(new FbmeContextOptions { Threads = 2 });

    public void Dispose() => _ctx.Dispose();

    private static FbmeRequest SysUnderX64(string archive, FbmeOutputMode output = FbmeOutputMode.Locations) => new()
    {
        Archives = [archive],
        Kind = FbmeArchiveKind.Zip,
        Folder = "drivers/x64",
        Extensions = [".sys"],
        Recursive = true,
        Output = output,
    };

    [Fact]
    public void Locations_mode_finds_stored_files_in_place()
    {
        using FbmeManifest m = _ctx.Extract(SysUnderX64(TestPaths.Zip("python_stored.zip")));

        var files = m.Files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        Assert.Equal(["drivers/x64/net.sys", "drivers/x64/sub/deep.sys"], files.Select(f => f.Path));
        Assert.All(files, f =>
        {
            Assert.True(f.Ok, f.Status.ToString());
            Assert.Equal(FbmeMethod.Stored, f.Method);
            Assert.True(f.DirectlyReadable);
            Assert.Equal(f.UncompressedSize, (ulong)f.Ranges.Sum(r => (long)r.Length));
        });
        Assert.Equal([3000UL, 5000UL], files.Select(f => f.UncompressedSize));
    }

    [Fact]
    public void Locations_point_at_the_real_bytes()
    {
        string archive = TestPaths.Zip("python_stored.zip");
        using FbmeManifest m = _ctx.Extract(SysUnderX64(archive));
        FbmeFileRecord net = m.Files.Single(f => f.Name == "net.sys");

        using var fs = File.OpenRead(archive);
        var bytes = new byte[net.UncompressedSize];
        int at = 0;
        foreach (FbmeByteRange r in net.Ranges)
        {
            fs.Position = (long)r.Offset;
            fs.ReadExactly(bytes, at, (int)r.Length);
            at += (int)r.Length;
        }
        Assert.Equal(ReadWithDotNet(archive, "drivers/x64/net.sys"), bytes);
    }

    [Fact]
    public void Callback_mode_delivers_each_file_in_order_in_chunks()
    {
        string archive = TestPaths.Zip("infozip_deflate.zip");
        var got = new ConcurrentDictionary<string, MemoryStream>();
        var lastSeen = new ConcurrentBag<string>();

        FbmeRequest req = SysUnderX64(archive, FbmeOutputMode.Callback) with
        {
            CallbackChunked = true,
            ChunkSize = 1024,
        };
        using FbmeManifest m = _ctx.Extract(req, (in FbmeChunk c) =>
        {
            MemoryStream ms = got.GetOrAdd(c.Path, _ => new MemoryStream());
            lock (ms)
            {
                Assert.Equal((long)c.Offset, ms.Length);
                ms.Write(c.Data);
            }
            if (c.Last)
            {
                lastSeen.Add(c.Path);
            }
            return FbmeCallbackAction.Continue;
        });

        Assert.Equal(2, lastSeen.Count);
        Assert.Equal(ReadWithDotNet(archive, "drivers/x64/net.sys"), got["drivers/x64/net.sys"].ToArray());
        Assert.Equal(ReadWithDotNet(archive, "drivers/x64/sub/deep.sys"), got["drivers/x64/sub/deep.sys"].ToArray());
        Assert.All(m.Files, f => Assert.True(f.Ok, f.Status.ToString()));
    }

    [Fact]
    public void An_exception_in_the_callback_stops_the_request_and_is_rethrown()
    {
        FbmeRequest req = SysUnderX64(TestPaths.Zip("infozip_deflate.zip"), FbmeOutputMode.Callback);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            _ctx.Extract(req, (in FbmeChunk _) => throw new InvalidOperationException("boom")));
        Assert.Equal("boom", ex.Message);
    }

    [Fact]
    public void Callback_output_without_a_handler_is_rejected()
    {
        FbmeRequest req = SysUnderX64(TestPaths.Zip("infozip_deflate.zip"), FbmeOutputMode.Callback);
        Assert.Throws<ArgumentException>(() => _ctx.Extract(req));
    }

    [Fact]
    public void Folder_mode_writes_the_files_to_disk()
    {
        using TempDir dir = TestPaths.NewTempDir();
        string archive = TestPaths.Zip("python_deflate_zip64.zip");
        FbmeRequest req = SysUnderX64(archive, FbmeOutputMode.Folder) with
        {
            OutputDir = dir.Path,
            FolderLayout = FbmeFolderLayout.Flat,
        };

        using FbmeManifest m = _ctx.Extract(req);

        var files = m.Files.ToList();
        Assert.Equal(2, files.Count);
        Assert.All(files, f =>
        {
            Assert.True(f.Ok, f.Status.ToString());
            // fbme reports paths with forward slashes on every platform.
            Assert.StartsWith(dir.Path.Replace('\\', '/'), f.DiskPath.Replace('\\', '/'), StringComparison.Ordinal);
            Assert.Equal(ReadWithDotNet(archive, f.Path), File.ReadAllBytes(f.DiskPath));
        });
    }

    [Fact]
    public void Cab_files_are_decoded()
    {
        var sizes = new ConcurrentDictionary<string, long>();
        FbmeRequest req = new()
        {
            Archives = [TestPaths.Cab("mszip.cab"), TestPaths.Cab("lzx21.cab")],
            Kind = FbmeArchiveKind.Cab,
            Recursive = true,
            Output = FbmeOutputMode.Callback,
        };

        using FbmeManifest m = _ctx.Extract(req, (in FbmeChunk c) =>
        {
            long length = c.Data.Length;
            sizes.AddOrUpdate(c.Path + "@" + c.GetRecord().SourceFile, length, (_, n) => n + length);
            return FbmeCallbackAction.Continue;
        });

        var files = m.Files.ToList();
        Assert.NotEmpty(files);
        Assert.All(files, f =>
        {
            Assert.True(f.Ok, $"{f.Path}: {f.Status}");
            Assert.Equal((long)f.UncompressedSize, sizes[f.Path + "@" + f.SourceFile]);
        });
    }

    [Fact]
    public void A_missing_archive_is_reported_in_the_manifest_not_thrown()
    {
        using FbmeManifest m = _ctx.Extract(SysUnderX64("/no/such/archive.zip"));

        Assert.NotEmpty(m.Records);
        Assert.All(m.Records, r => Assert.False(r.Ok));
    }

    [Fact]
    public void A_cancelled_token_stops_the_request()
    {
        using var cancel = new FbmeCancelToken();
        cancel.Cancel();

        using FbmeManifest m = _ctx.Extract(SysUnderX64(TestPaths.Zip("infozip_deflate.zip")), cancel: cancel);

        Assert.DoesNotContain(m.Files, f => f.Ok);
    }

    [Fact]
    public void The_manifest_can_be_written_as_json_and_csv()
    {
        using TempDir dir = TestPaths.NewTempDir();
        using FbmeManifest m = _ctx.Extract(SysUnderX64(TestPaths.Zip("python_stored.zip")));

        string json = Path.Combine(dir.Path, "m.json");
        string csv = Path.Combine(dir.Path, "m.csv");
        m.WriteJson(json);
        m.WriteCsv(csv);

        Assert.Contains("deep.sys", File.ReadAllText(json), StringComparison.Ordinal);
        Assert.Contains("deep.sys", File.ReadAllText(csv), StringComparison.Ordinal);
    }

    private static byte[] ReadWithDotNet(string archive, string path)
    {
        using ZipArchive zip = ZipFile.OpenRead(archive);
        using Stream s = zip.GetEntry(path)!.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
