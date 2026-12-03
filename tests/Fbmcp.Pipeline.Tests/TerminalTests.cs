// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;

namespace Fbmcp.Pipeline.Tests;

/// <summary>The terminal of each archive (docs/features/terminals.md), on the rows and in the result.</summary>
public sealed class TerminalTests : IDisposable
{
    private const string Attributes = """[ "msg" ]""";

    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private string LogZip(string name, int lines = 3, params (string Path, string Content, bool Stored)[] more) =>
        _fx.Zip(name, [("logs/app.log", Fixture.LogLines(lines), false), .. more]);

    private RunResult Run(string terminal, params string[] archives)
    {
        var wf = _fx.Workflow(attributes: Attributes, extra: $$""", "terminal": {{terminal}}""");
        return _fx.Run(wf, archives);
    }

    /// <summary>Each CSV row's terminal, by the archive's file name.</summary>
    private Dictionary<string, HashSet<string>> TerminalsByArchive() =>
        _fx.CsvTable().GroupBy(r => Path.GetFileName(r["archive"]))
            .ToDictionary(g => g.Key, g => g.Select(r => r["terminal"]).ToHashSet());

    [Fact]
    public void Archives_of_several_terminals_in_one_run_each_get_their_own()
    {
        string a = LogZip("ArchMan_0890_250105030357_LOGS.zip");
        string b = LogZip("ArchMan_0905_250105030357_LOGS.zip", lines: 5);

        RunResult r = Run("""{ "source": "archiveName", "pattern": "^ArchMan_(?<terminal>\\d+)_" }""", a, b);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        var byArchive = TerminalsByArchive();
        Assert.Equal(["0890"], byArchive["ArchMan_0890_250105030357_LOGS.zip"]);
        Assert.Equal(["0905"], byArchive["ArchMan_0905_250105030357_LOGS.zip"]);
        Assert.Equal("0890", r.Archives.Single(x => x.Path == a).Terminal);
        Assert.Equal("archiveName", r.Terminals.Single(t => t.Archive == a).Source);
    }

    [Fact]
    public void Group_one_is_used_when_there_is_no_terminal_group()
    {
        RunResult r = Run("""{ "source": "archiveName", "pattern": "^T(\\d+)-" }""", LogZip("T77-logs.zip"));
        Assert.Equal("77", r.Archives[0].Terminal);
    }

    [Fact]
    public void The_machine_name_is_the_terminal_of_every_archive()
    {
        RunResult r = Run("""{ "source": "machineName" }""", LogZip("a.zip"), LogZip("b.zip"));

        Assert.All(r.Archives, a => Assert.Equal(Environment.MachineName, a.Terminal));
        Assert.All(_fx.CsvTable(), row => Assert.Equal(Environment.MachineName, row["terminal"]));
    }

    [Fact]
    public void Without_a_terminal_setting_the_column_is_empty()
    {
        RunResult r = _fx.Run(_fx.Workflow(attributes: Attributes), [LogZip("a.zip")]);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal("", r.Archives[0].Terminal);
        Assert.All(_fx.CsvTable(), row => Assert.Equal("", row["terminal"]));
    }

    [Theory]
    [InlineData("Config/terminal.ini")] // A path below the root.
    [InlineData("terminal.ini")]        // A file name, found in any folder.
    public void A_file_in_the_same_archive_names_the_terminal(string file)
    {
        string zip = LogZip("a.zip", 3, ("Config/terminal.ini", "[atm]\nTerminalId = ATM-42\nOther=1\n", false));

        RunResult r = Run($$"""{ "source": "archiveFile", "file": "{{file}}", "pattern": "TerminalId\\s*=\\s*(?<terminal>[\\w-]+)" }""", zip);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error + string.Join("; ", r.Warnings));
        Assert.Equal("ATM-42", r.Archives[0].Terminal);
        Assert.Equal("Config/terminal.ini", r.Terminals[0].File);
        Assert.Equal(zip, r.Terminals[0].HoldingArchive);
        Assert.All(_fx.CsvTable(), row => Assert.Equal("ATM-42", row["terminal"]));
    }

    [Fact]
    public void A_utf16_file_without_a_bom_is_decoded()
    {
        string zip = _fx.ZipBytes("a.zip",
            ("logs/app.log", Encoding.UTF8.GetBytes(Fixture.LogLines(2)), false),
            ("id.xml", Encoding.Unicode.GetBytes("<T>0891</T>"), true));

        RunResult r = Run("""{ "source": "archiveFile", "file": "id.xml", "pattern": "<T>(\\d+)</T>" }""", zip);

        Assert.Equal("0891", r.Archives[0].Terminal);
    }

    [Fact]
    public void A_sibling_archive_of_the_same_set_can_hold_the_file()
    {
        string logs1 = LogZip("ArchMan_0890_250105030357_LOGS.zip");
        string logs2 = LogZip("ArchMan_0891_250105030357_LOGS.zip");
        _fx.Zip("ArchMan_0890_250105030357_CONFIG.zip", ("cfg/terminal.ini", "TerminalId=NORTH-1\n", false));
        _fx.Zip("ArchMan_0891_250105030357_CONFIG.zip", ("cfg/terminal.ini", "TerminalId=SOUTH-2\n", false));

        RunResult r = Run("""
            { "source": "archiveFile", "file": "terminal.ini", "pattern": "TerminalId=(?<terminal>\\S+)",
              "archive": { "match": "^(?<set>ArchMan_\\d+_\\d+)_", "name": "{set}_CONFIG.zip" } }
            """, logs1, logs2);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error + string.Join("; ", r.Warnings));
        Assert.Equal("NORTH-1", r.Archives.Single(a => a.Path == logs1).Terminal);
        Assert.Equal("SOUTH-2", r.Archives.Single(a => a.Path == logs2).Terminal);
        Assert.EndsWith("ArchMan_0890_250105030357_CONFIG.zip", r.Terminals.Single(t => t.Archive == logs1).HoldingArchive, StringComparison.Ordinal);
        // Only the log archives are analyzed: no rows come from the config archives.
        Assert.Equal(2, r.Archives.Count);
    }

    [Fact]
    public void A_missing_terminal_leaves_the_archive_out_by_default()
    {
        string good = LogZip("ArchMan_0890_1_LOGS.zip");
        string bad = LogZip("other.zip");

        RunResult r = Run("""{ "source": "archiveName", "pattern": "^ArchMan_(?<terminal>\\d+)_" }""", good, bad);

        Assert.Equal(RunStatus.PartiallySucceeded, r.Status);
        ArchiveResult left = r.Archives.Single(a => a.Path == bad);
        Assert.Equal("TerminalNotFound", left.Status);
        Assert.Null(left.Terminal);
        Assert.Contains("does not match", r.Terminals.Single(t => t.Archive == bad).Error, StringComparison.Ordinal);
        Assert.DoesNotContain(r.Files, f => f.Archive == bad);
        Assert.Equal(["ArchMan_0890_1_LOGS.zip"], TerminalsByArchive().Keys);
    }

    [Fact]
    public void A_run_where_no_archive_has_a_terminal_fails()
    {
        RunResult r = Run("""{ "source": "archiveName", "pattern": "^ArchMan_(\\d+)_" }""", LogZip("x.zip"));

        Assert.Equal(RunStatus.Failed, r.Status);
        Assert.Contains("no archive has a terminal", r.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "action": "empty" }""", "")]
    [InlineData("""{ "action": "value", "value": "UNKNOWN" }""", "UNKNOWN")]
    public void On_missing_can_report_an_empty_or_fixed_terminal(string onMissing, string expected)
    {
        RunResult r = Run($$"""{ "source": "archiveFile", "file": "terminal.ini", "pattern": "Id=(\\w+)", "onMissing": {{onMissing}} }""",
            LogZip("a.zip"));

        Assert.Equal(RunStatus.Succeeded, r.Status);
        Assert.Equal(expected, r.Archives[0].Terminal);
        Assert.Contains("is not in", r.Terminals[0].Error, StringComparison.Ordinal);
        Assert.Contains(r.Warnings, w => w.Contains("terminal", StringComparison.Ordinal));
        Assert.All(_fx.CsvTable(), row => Assert.Equal(expected, row["terminal"]));
    }

    [Fact]
    public void A_terminal_file_larger_than_the_limit_counts_as_missing()
    {
        string zip = LogZip("a.zip", 3, ("terminal.ini", "Id=X\n" + new string('#', 4000), false));

        RunResult r = Run("""{ "source": "archiveFile", "file": "terminal.ini", "pattern": "Id=(\\w+)", "maxFileKb": 1, "onMissing": { "action": "empty" } }""", zip);

        Assert.Contains("maxFileKb", r.Terminals[0].Error, StringComparison.Ordinal);
        Assert.Equal("", r.Archives[0].Terminal);
    }

    [Fact]
    public void A_holding_archive_outside_the_allowed_roots_is_not_read()
    {
        string logs = LogZip("ArchMan_1_2_LOGS.zip");
        _fx.Zip("ArchMan_1_2_CONFIG.zip", ("terminal.ini", "Id=X\n", false));
        var wf = _fx.Workflow(attributes: Attributes, extra: """
            , "terminal": { "source": "archiveFile", "file": "terminal.ini", "pattern": "Id=(\\w+)",
                "archive": { "match": "^(?<set>ArchMan_\\d+_\\d+)_", "name": "{set}_CONFIG.zip" },
                "onMissing": { "action": "empty" } }
            """);
        // The sibling is a link in the allowed folder to a file outside it: it must not be read.
        string allowed = Path.Combine(_fx.Root, "allowed");
        Directory.CreateDirectory(allowed);
        string moved = Path.Combine(allowed, Path.GetFileName(logs));
        File.Move(logs, moved);
        File.CreateSymbolicLink(Path.Combine(allowed, "ArchMan_1_2_CONFIG.zip"), Path.Combine(_fx.Root, "in", "ArchMan_1_2_CONFIG.zip"));

        RunResult r = _fx.Run(wf, [moved], allowedRoots: [allowed]);

        Assert.Contains("not under an allowed input root", r.Terminals[0].Error, StringComparison.Ordinal);
        Assert.Equal("", r.Archives[0].Terminal);
    }

    [Fact]
    public void Holding_names_are_built_from_the_match_groups()
    {
        var a = new Fbmcp.Config.Model.TerminalArchiveConfig { Match = "^(?<set>A_\\d+)_", Name = "{set}_CONFIG.cab" };
        Assert.Equal("A_12_CONFIG.cab", TerminalResolver.HoldingName("A_12_LOGS.cab", a, out string? error));
        Assert.Null(error);

        Assert.Null(TerminalResolver.HoldingName("B_12_LOGS.cab", a, out error));
        Assert.Contains("does not match", error, StringComparison.Ordinal);

        var unknown = a with { Name = "{other}.cab" };
        Assert.Null(TerminalResolver.HoldingName("A_12_LOGS.cab", unknown, out error));
        Assert.Contains("{other}", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'a' }, "a")]
    [InlineData(new byte[] { 0xFF, 0xFE, (byte)'a', 0 }, "a")]
    [InlineData(new byte[] { 0xFE, 0xFF, 0, (byte)'a' }, "a")]
    [InlineData(new byte[] { (byte)'a', 0, (byte)'b', 0 }, "ab")]
    [InlineData(new byte[] { (byte)'a', (byte)'b' }, "ab")]
    public void Terminal_files_are_decoded_by_their_bom_or_their_zero_bytes(byte[] bytes, string expected) =>
        Assert.Equal(expected, TerminalResolver.Decode(bytes, Fbmcp.Config.Model.TerminalFileEncoding.Auto));
}
