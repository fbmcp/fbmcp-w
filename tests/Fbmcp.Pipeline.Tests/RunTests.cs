// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fbme;
using Fbmcp.Tests;

namespace Fbmcp.Pipeline.Tests;

public sealed class RunTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private string TwoLogZip() => _fx.Zip("setup.zip",
        ("logs/app.log", Fixture.LogLines(30), false),
        ("logs/sub/db.log", Fixture.LogLines(20, hour: 11), true),
        ("logs/readme.txt", "not a log", false));

    [Fact]
    public void Auto_parses_stored_and_deflate_files_in_place()
    {
        RunResult r = _fx.Run(_fx.Workflow(), [TwoLogZip()]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal(2, r.Files.Count);
        FileResult app = r.Files.Single(f => f.Path == "logs/app.log");
        FileResult db = r.Files.Single(f => f.Path == "logs/sub/db.log");
        Assert.Equal(FileRoute.Compressed, app.Route);
        Assert.Equal(FileRoute.Compressed, db.Route); // Stored, loaded with its CRC checked.
        Assert.Equal(30UL, app.RecordsMatched);
        Assert.Equal(50UL, r.Report!.RowsOut);
        Assert.Equal(50, _fx.CsvRows().Count);
        Assert.Contains("logs/app.log,1,ERROR,message 0", _fx.CsvRows());
    }

    [Theory]
    [InlineData("auto", "")]
    [InlineData("locations", "")]
    [InlineData("callback", "")]
    [InlineData("callback", """, "callback": { "chunked": true, "chunkSizeKb": 1, "serial": true }""")]
    [InlineData("callback", """, "callback": { "chunked": true, "chunkSizeKb": 1 }""")]
    [InlineData("callback", """, "callback": { "chunked": false }""")]
    [InlineData("folder", "")]
    public void Every_strategy_reports_the_same_rows(string strategy, string callback)
    {
        string zip = _fx.Zip("big.zip",
            ("logs/a.log", Fixture.LogLines(3000), false),
            ("logs/b.log", Fixture.LogLines(500, hour: 12), true));
        string extract = $$"""{ "match": { "extensions": [".log"], "recursive": true }, "strategy": "{{strategy}}"{{callback}} }""";

        RunResult r = _fx.Run(_fx.Workflow(extract), [zip]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error + string.Join("; ", r.Files.Select(f => f.Error)));
        Assert.Equal(3500UL, r.Report!.RowsOut);
        List<string> rows = _fx.CsvRows();
        Assert.Equal(3500, rows.Count);
        Assert.Equal(3500, rows.Distinct().Count());
        Assert.Contains("logs/a.log,3000,INFO,message 2999", rows);
    }

    [Fact]
    public void Callback_and_folder_record_the_sha256_of_each_file()
    {
        string content = Fixture.LogLines(10);
        string zip = _fx.Zip("one.zip", ("logs/a.log", content, false));
        string expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

        foreach (string strategy in new[] { "callback", "folder" })
        {
            RunResult r = _fx.Run(_fx.Workflow($$"""{ "match": { "extensions": [".log"], "recursive": true }, "strategy": "{{strategy}}" }""",
                extra: """, "audit": { "hashFiles": true }"""), [zip]);
            Assert.Equal(expected, Assert.Single(r.Files).Sha256);
            Assert.False(Directory.Exists(Path.Combine(r.RunDirectory, "extracted")), "extracted files must be deleted");
        }
        // Decoded bytes are hashed only when audit asks: it cost 6.7 µs per stored row (docs/performance/avoided-work.md).
        RunResult plain = _fx.Run(_fx.Workflow("""{ "match": { "extensions": [".log"], "recursive": true }, "strategy": "callback" }"""), [zip]);
        Assert.Null(Assert.Single(plain.Files).Sha256);
    }

    [Fact]
    public void Hash_files_also_hashes_files_read_in_place()
    {
        string a = Fixture.LogLines(10);
        string b = Fixture.LogLines(7);
        string zip = _fx.Zip("two.zip", ("logs/a.log", a, false), ("logs/b.log", b, true));

        RunResult r = _fx.Run(_fx.Workflow(extra: """, "audit": { "hashFiles": true }"""), [zip]);

        Assert.Equal(Sha(a), r.Files.Single(f => f.Path == "logs/a.log").Sha256);
        Assert.Equal(Sha(b), r.Files.Single(f => f.Path == "logs/b.log").Sha256);
        Assert.Null(_fx.Run(_fx.Workflow(), [zip]).Files[0].Sha256);

        static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    }

    [Theory]
    [InlineData("cab/mszip.cab", FileRoute.Stream)]
    [InlineData("cab/lzx21.cab", FileRoute.Stream)]
    [InlineData("cab/lzx15.cab", FileRoute.Stream)]
    [InlineData("cab/stored.cab", FileRoute.Ranges)] // Stored CAB data is read in place.
    public void Cab_files_are_parsed(string cab, FileRoute route)
    {
        string path = Fixture.FbmeTestData(cab);
        RunResult r = _fx.Run(_fx.Workflow("""{ "kind": "cab", "match": { "recursive": true } }""", parse: """{ "parser": "lines" }""",
            attributes: "[]"), [path]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error + string.Join("; ", r.Files.Select(f => f.Error)));
        Assert.NotEmpty(r.Files);
        Assert.All(r.Files, f => Assert.Equal(route, f.Route));
        Assert.Equal(LinesByOracle(path, FbmeArchiveKind.Cab), r.Report!.RowsOut);
    }

    [Fact]
    public void Locations_strategy_cannot_read_cab_files_in_place()
    {
        RunResult r = _fx.Run(_fx.Workflow("""{ "kind": "cab", "match": { "recursive": true }, "strategy": "locations" }""",
            parse: """{ "parser": "lines" }""", attributes: "[]"), [Fixture.FbmeTestData("cab/mszip.cab")]);

        Assert.Equal(RunStatus.Failed, r.Status);
        Assert.All(r.Files, f => Assert.Contains("cannot be read in place", f.Error, StringComparison.Ordinal));
    }

    [Fact]
    public void Files_in_a_cab_inside_a_zip_are_parsed()
    {
        byte[] cab = File.ReadAllBytes(Fixture.FbmeTestData("cab/mszip.cab"));
        string zip = _fx.ZipBytes("nested.zip", ("drivers/inner.cab", cab, false), ("other.txt", "x"u8.ToArray(), false));

        RunResult r = _fx.Run(_fx.Workflow("""{ "kind": "zipWithCab", "match": { "recursive": true } }""", parse: """{ "parser": "lines" }""",
            attributes: "[]"), [zip]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error + string.Join("; ", r.Files.Select(f => f.Error)));
        Assert.NotEmpty(r.Files);
        Assert.All(r.Files, f => Assert.Equal("drivers/inner.cab", f.InnerArchive));
        Assert.Equal(LinesByOracle(Fixture.FbmeTestData("cab/mszip.cab"), FbmeArchiveKind.Cab), r.Report!.RowsOut);
        Assert.All(_fx.CsvTable(), row => Assert.Equal("drivers/inner.cab", row["inner_archive"]));
    }

    [Fact]
    public void The_filter_is_applied_before_reporting()
    {
        RunResult r = _fx.Run(_fx.Workflow(parse: $$"""
            { "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "WARN" } }
            """), [TwoLogZip()]);

        // WARN: i % 5 == 0 and i % 3 != 0 → 30 lines: 5, 10, 20, 25; 20 lines: 5, 10.
        Assert.Equal(6UL, r.Report!.RowsOut);
        Assert.All(_fx.CsvRows(), row => Assert.Contains(",WARN,", row, StringComparison.Ordinal));
    }

    [Fact]
    public void An_unusable_fbmdr_license_fails_the_run_before_it_reports()
    {
        string expired = Path.Combine(_fx.Root, "fbmdr-expired.lic");
        File.WriteAllText(expired, TestLicenseBootstrap.ExpiredLicense("fbmdr"));

        RunResult r = _fx.Run(_fx.Workflow(), [TwoLogZip()], fbmdrLicensePath: expired);

        Assert.Equal(RunStatus.Failed, r.Status);
        Assert.Contains("fbmdr license", r.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(_fx.Csv));
    }

    [Fact]
    public void A_file_with_a_bad_crc_fails_alone_and_the_run_partially_succeeds()
    {
        string zip = TwoLogZip();
        CorruptCentralCrc(zip, "logs/app.log");

        RunResult r = _fx.Run(_fx.Workflow(), [zip]);

        Assert.True(r.Status == RunStatus.PartiallySucceeded,
            string.Join("; ", r.Files.Select(f => $"{f.Path} {f.Route} {f.ExtractStatus} {f.ParseStatus} {f.Error}")));
        Assert.False(r.Files.Single(f => f.Path == "logs/app.log").Ok);
        Assert.True(r.Files.Single(f => f.Path == "logs/sub/db.log").Ok);
        Assert.Equal(20UL, r.Report!.RowsOut);
    }

    [Fact]
    public void A_stored_file_with_a_bad_crc_fails_unless_crc_checks_are_skipped()
    {
        string zip = TwoLogZip();
        CorruptCentralCrc(zip, "logs/sub/db.log");

        RunResult checkedRun = _fx.Run(_fx.Workflow(), [zip]);
        FileResult db = checkedRun.Files.Single(f => f.Path == "logs/sub/db.log");
        Assert.False(db.Ok);
        Assert.Equal("ChecksumMismatch", db.ParseStatus);

        RunResult unchecked_ = _fx.Run(_fx.Workflow("""{ "match": { "extensions": [".log"], "recursive": true }, "callback": { "skipCrcCheck": true } }"""), [zip]);
        FileResult zeroCopy = unchecked_.Files.Single(f => f.Path == "logs/sub/db.log");
        Assert.True(zeroCopy.Ok);
        Assert.Equal(FileRoute.Ranges, zeroCopy.Route);
    }

    [Fact]
    public async Task Concurrent_runs_can_share_a_parser_plugin()
    {
        // fbmp's parser registry is process-wide: each run must not unload the other's plugin.
        string ext = OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        string plugin = Path.Combine(AppContext.BaseDirectory, "test-plugins", "fbmp_colon" + ext);
        var entries = Enumerable.Range(0, 20).Select(i => ($"logs/{i:D2}.log", "level: warn\nmsg: hello\n", false)).ToArray();
        string zip = _fx.Zip("colon.zip", entries);
        var wf = _fx.Workflow(
            parse: $$"""{ "parser": "colon", "plugins": [ {{JsonSerializer.Serialize(plugin)}} ] }""",
            attributes: "[]",
            reporters: """[ { "type": "null" } ]""");

        RunResult[] results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => _fx.Run(wf, [zip]))));

        Assert.All(results, r => Assert.True(r.Status == RunStatus.Succeeded, r.Error));
        Assert.Equal(0, Fbmp.FbmpPluginRegistry.Count);
    }

    [Fact]
    public void Run_folders_are_private_to_their_owner()
    {
        if (OperatingSystem.IsWindows()) return; // Windows uses inherited access rules.
        RunResult r = _fx.Run(_fx.Workflow(), [TwoLogZip()]);
        Assert.Equal(Fbmcp.Audit.PrivateDirectory.OwnerOnly, File.GetUnixFileMode(r.RunDirectory));
    }

    [Fact]
    public void No_matching_files_is_a_success_with_a_warning()
    {
        RunResult r = _fx.Run(_fx.Workflow("""{ "match": { "extensions": [".nothing"] } }"""), [TwoLogZip()]);

        Assert.Equal(RunStatus.Succeeded, r.Status);
        Assert.Contains(r.Warnings, w => w.Contains("no files matched", StringComparison.Ordinal));
    }

    [Fact]
    public void A_missing_archive_fails_the_run_before_anything_is_read()
    {
        RunResult r = _fx.Run(_fx.Workflow(), [_fx.Input("nope.zip")]);

        Assert.Equal(RunStatus.Failed, r.Status);
        Assert.Contains("does not exist", r.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(_fx.Csv));
    }

    [Fact]
    public void Archives_outside_the_allowed_roots_are_refused()
    {
        string zip = TwoLogZip();
        string allowed = Path.Combine(_fx.Root, "allowed");
        Directory.CreateDirectory(allowed);

        RunResult outside = _fx.Run(_fx.Workflow(), [zip], allowedRoots: [allowed]);
        Assert.Equal(RunStatus.Failed, outside.Status);
        Assert.Contains("not under an allowed input root", outside.Error, StringComparison.Ordinal);

        // A link inside the allowed root that points outside it is refused too.
        // (Windows needs a privilege or developer mode to create links; skip that part there.)
        string link = Path.Combine(allowed, "link.zip");
        bool linked = true;
        try
        {
            File.CreateSymbolicLink(link, zip);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            linked = false;
        }
        if (linked)
        {
            Assert.Equal(RunStatus.Failed, _fx.Run(_fx.Workflow(), [link], allowedRoots: [allowed]).Status);
        }

        string inside = Path.Combine(allowed, "ok.zip");
        File.Copy(zip, inside);
        Assert.Equal(RunStatus.Succeeded, _fx.Run(_fx.Workflow(), [inside], allowedRoots: [allowed]).Status);
    }

    [Fact]
    public void A_cancelled_run_stops_and_says_so()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        RunResult r = _fx.Run(_fx.Workflow(), [TwoLogZip()], ct: cts.Token);
        Assert.Equal(RunStatus.Cancelled, r.Status);
    }

    [Fact]
    public void Cancelling_during_a_run_stops_it_early()
    {
        var entries = Enumerable.Range(0, 200).Select(i => ($"logs/{i:D3}.log", Fixture.LogLines(50), false)).ToArray();
        string zip = _fx.Zip("many.zip", entries);
        using var cts = new CancellationTokenSource();
        var observer = new CancelOnFirstFile(cts);

        RunResult r = _fx.Run(_fx.Workflow("""{ "match": { "extensions": [".log"], "recursive": true }, "strategy": "callback", "callback": { "serial": true } }"""),
            [zip], observer, ct: cts.Token);

        Assert.Equal(RunStatus.Cancelled, r.Status);
        Assert.True(r.Files.Count(f => f.Ok) < 200, "the run should stop before all files are parsed");
    }

    [Fact]
    public async Task A_failing_reporter_fails_the_run_without_hanging()
    {
        var wf = _fx.Workflow(reporters: """
            [ { "type": "http", "url": "http://127.0.0.1:9/ingest", "timeout_ms": 500, "retry": { "max": 0 }, "on_failure": "fail" } ]
            """);

        // WaitAsync throws TimeoutException if the run hangs when fbmdr fails.
        RunResult r = await Task.Run(() => _fx.Run(wf, [TwoLogZip()])).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatus.Failed, r.Status);
        Assert.NotNull(r.Error);
    }

    [Fact]
    public async Task Callback_mode_with_many_files_and_failing_reporter_does_not_hang()
    {
        var entries = Enumerable.Range(0, 12).Select(i => ($"logs/{i:D2}.log", Fixture.LogLines(100), false)).ToArray();
        string zip = _fx.Zip("many-fail.zip", entries);
        var wf = _fx.Workflow(
            extract: """{ "match": { "extensions": [".log"], "recursive": true }, "strategy": "callback" }""",
            reporters: """[ { "type": "http", "url": "http://127.0.0.1:9/ingest", "timeout_ms": 500, "retry": { "max": 0 }, "on_failure": "fail" } ]""");

        RunResult r = await Task.Run(() => _fx.Run(wf, [zip])).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatus.Failed, r.Status);
        Assert.NotNull(r.Error);
    }

    [Fact]
    public void The_run_record_holds_the_result_and_the_config_without_secrets()
    {
        var wf = _fx.Workflow(reporters: """[ { "type": "csv", "path": "${env:FBMCP_TEST_OUT:-out/report.csv}" } ]""");
        RunResult r = _fx.Run(wf, [TwoLogZip()]);

        string json = File.ReadAllText(Path.Combine(r.RunDirectory, WorkflowRunner.RunFileName));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(r.RunId, doc.RootElement.GetProperty("result").GetProperty("runId").GetString());
        Assert.Equal("succeeded", doc.RootElement.GetProperty("result").GetProperty("status").GetString());
        Assert.Contains("${env:FBMCP_TEST_OUT", json, StringComparison.Ordinal);
        Assert.Equal(r.ConfigHash, wf.Hash);
        Assert.True(RunIds.IsValid(r.RunId));
    }

    [Fact]
    public void Events_come_in_order()
    {
        var observer = new CollectingObserver();
        RunResult r = _fx.Run(_fx.Workflow(), [TwoLogZip()], observer: observer);

        Assert.Contains(observer.Events, e => e.Type == ResourceSampler.EventType && e.Data["ramBytes"] is not null);
        Assert.NotNull(r.Stats);
        Assert.Equal(2, r.Stats.Files);
        Assert.Equal(r.Report!.RowsOut, r.Stats.Rows);
        Assert.Equal(r.Archives.Sum(a => a.Size), r.Stats.Bytes);
        Assert.NotNull(r.Stats.RamPeakBytes);

        var types = observer.Events.Where(e => e.Type != ResourceSampler.EventType).Select(e => e.Type).ToList();
        Assert.Equal(RunEventTypes.RunStarted, types[0]);
        Assert.Equal(RunEventTypes.ArchiveChecked, types[1]);
        Assert.Equal(RunEventTypes.RunFinished, types[^1]);
        Assert.Equal(2, types.Count(t => t == RunEventTypes.FileFinished));
        Assert.All(observer.Events, e => Assert.Equal(r.RunId, e.RunId));
        Assert.Equal(r.Archives[0].Sha256, observer.Events.First(e => e.Type == RunEventTypes.ArchiveChecked).Data["sha256"]!.ToString());
    }

    /// <summary>Counts the lines of every file in an archive, as fbme decodes them.</summary>
    private static ulong LinesByOracle(string archive, FbmeArchiveKind kind)
    {
        ulong lines = 0;
        using var ctx = new FbmeContext();
        using FbmeManifest m = ctx.Extract(new FbmeRequest
        {
            Archives = [archive],
            Kind = kind,
            Recursive = true,
            Output = FbmeOutputMode.Callback,
            CallbackSerial = true,
        }, (in FbmeChunk c) =>
        {
            int n = c.Data.Count((byte)'\n');
            bool tail = c.Data.Length > 0 && c.Data[^1] != (byte)'\n';
            Interlocked.Add(ref lines, (ulong)(n + (tail ? 1 : 0)));
            return FbmeCallbackAction.Continue;
        });
        return lines;
    }

    /// <summary>Changes a file's CRC in both the local header and the central directory.</summary>
    private static void CorruptCentralCrc(string zip, string entry)
    {
        byte[] bytes = File.ReadAllBytes(zip);
        byte[] name = Encoding.UTF8.GetBytes(entry);
        int changed = 0;
        for (int i = 0; i + 46 < bytes.Length; i++)
        {
            bool central = bytes[i] == 0x50 && bytes[i + 1] == 0x4b && bytes[i + 2] == 1 && bytes[i + 3] == 2
                           && bytes.AsSpan(i + 46, name.Length).SequenceEqual(name);
            bool local = bytes[i] == 0x50 && bytes[i + 1] == 0x4b && bytes[i + 2] == 3 && bytes[i + 3] == 4
                         && bytes.AsSpan(i + 30, name.Length).SequenceEqual(name);
            if (central) bytes[i + 16] ^= 0xFF;
            if (local) bytes[i + 14] ^= 0xFF;
            if (central || local) changed++;
        }
        Assert.Equal(2, changed);
        File.WriteAllBytes(zip, bytes);
    }

    private sealed class CancelOnFirstFile(CancellationTokenSource cts) : IRunObserver
    {
        public void OnEvent(RunEvent e)
        {
            if (e.Type == RunEventTypes.FileFinished)
            {
                cts.Cancel();
            }
        }
    }
}
