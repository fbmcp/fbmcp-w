// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Fbmcp.Cli;

namespace Fbmcp.Cli.Tests;

/// <summary>Runs the real commands in-process against a copy of examples/.</summary>
public sealed class CliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fbmcp-cli-tests-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string> _env = new() { ["FBMCP_AUDIT_KEY"] = new string('k', 32) };

    public CliTests() => CopyExamples(Path.Combine(RepoRoot(), "examples"), _root);

    /// <summary>
    /// Copies only the instance config and the workflow files. Running the examples in place
    /// leaves an audit trail, history and reports behind, signed with another key; copying
    /// those would make every audited command fail.
    /// </summary>
    private static void CopyExamples(string examples, string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "workflows"));
        File.Copy(Path.Combine(examples, "fbmcp.json"), Path.Combine(root, "fbmcp.json"));
        foreach (string file in Directory.EnumerateFiles(Path.Combine(examples, "workflows"), "*.json"))
        {
            File.Copy(file, Path.Combine(root, "workflows", Path.GetFileName(file)));
        }
    }

    [Fact]
    public void Sandbox_reads_the_config_on_stdin_and_writes_the_result_as_json_without_an_audit_trail()
    {
        string dir = Path.Combine(_root, "sb");
        Directory.CreateDirectory(Path.Combine(dir, "input"));
        File.WriteAllText(Path.Combine(dir, "input", "paste.log"),
            "2026-11-29T10:00:01Z [WARN] io db: timeout after 5s\n2026-11-29T10:00:02Z [INFO] io db: fine\n");
        string workflow = File.ReadAllText(Path.Combine(_root, "workflows", "driver-logs.json"));
        using var stdin = new StringReader("{ \"workflow\": " + workflow + ", \"machineName\": \"ATM-1\" }");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int code = CliApp.Run(["sandbox", "--dir", dir, "--input", "paste.log", "--config", Config], output, error, _env,
            remoteHandler: null, agentOptions: null, CancellationToken.None, stdin);

        Assert.True(code == ExitCodes.Ok, error.ToString());
        using JsonDocument doc = JsonDocument.Parse(output.ToString());
        JsonElement root = doc.RootElement;
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(2, root.GetProperty("lines").GetProperty("total").GetInt64());
        Assert.True(root.GetProperty("run").GetProperty("files").GetArrayLength() > 0);
        // No audit trail, no history: the sandbox leaves nothing in the instance's folders.
        Assert.False(Directory.Exists(Path.Combine(_root, "audit")));
        Assert.False(Directory.Exists(Path.Combine(_root, "workflows", "history")));
        // The server's folders are not in the result.
        Assert.DoesNotContain(Path.GetFullPath(dir), output.ToString(), StringComparison.Ordinal);
        Assert.Contains("input/wrapped/paste.log.zip", output.ToString(), StringComparison.Ordinal);
        // The logs never reach stderr.
        Assert.DoesNotContain("timeout after", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sandbox_rejects_a_request_that_is_not_json_without_quoting_it()
    {
        string dir = Path.Combine(_root, "sb2");
        Directory.CreateDirectory(Path.Combine(dir, "input"));
        File.WriteAllText(Path.Combine(dir, "input", "a.log"), "x\n");
        using var stdin = new StringReader("secret-card-4111 not json");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int code = CliApp.Run(["sandbox", "--dir", dir, "--input", "a.log", "--config", Config], output, error, _env,
            remoteHandler: null, agentOptions: null, CancellationToken.None, stdin);

        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.DoesNotContain("4111", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Leftovers_of_running_the_examples_in_place_are_not_copied()
    {
        string examples = Path.Combine(_root, "fake-examples");
        string target = Path.Combine(_root, "fake-copy");
        Directory.CreateDirectory(Path.Combine(examples, "audit"));
        Directory.CreateDirectory(Path.Combine(examples, "workflows", "history", "w"));
        File.WriteAllText(Path.Combine(examples, "fbmcp.json"), "{}");
        File.WriteAllText(Path.Combine(examples, "workflows", "w.json"), "{}");
        File.WriteAllText(Path.Combine(examples, "audit", "head.json"), "{}");
        File.WriteAllText(Path.Combine(examples, "workflows", "history", "w", "r1.json"), "{}");

        CopyExamples(examples, target);

        Assert.True(File.Exists(Path.Combine(target, "fbmcp.json")));
        Assert.True(File.Exists(Path.Combine(target, "workflows", "w.json")));
        Assert.False(Directory.Exists(Path.Combine(target, "audit")));
        Assert.False(Directory.Exists(Path.Combine(target, "workflows", "history")));
    }

    private string Config => Path.Combine(_root, "fbmcp.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp files are harmless.
        }
    }

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = CliApp.Run([.. args, "--config", Config], output, error, _env);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public void Version_shows_the_native_libraries()
    {
        var (code, output, _) = Run("version");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("fbme ", output, StringComparison.Ordinal);
        Assert.Contains("fbmdr ", output, StringComparison.Ordinal);
        Assert.Contains("fbma ", output, StringComparison.Ordinal);
        Assert.Contains("fbmq ", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_passes_for_the_examples()
    {
        var (code, output, error) = Run("validate");
        Assert.True(code == ExitCodes.Ok, error);
        Assert.Contains("ok: driver-logs", output, StringComparison.Ordinal);
        Assert.Contains("0 error(s)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_fails_with_code_2_and_names_the_problem()
    {
        _env.Remove("FBMCP_AUDIT_KEY");
        File.WriteAllText(Path.Combine(_root, "workflows", "broken.json"), """{ "id": "broken", "parse": { "parser": "pattern" } }""");

        var (code, _, error) = Run("validate");

        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.Contains("FBMCP_AUDIT_KEY", error, StringComparison.Ordinal);
        Assert.Contains("parse.settings.pattern", error, StringComparison.Ordinal);
        Assert.Contains("report.reporters", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_with_set_needs_a_workflow() =>
        Assert.Equal(ExitCodes.InvalidConfig, Run("validate", "--set", "parse.parser=jsonl").Code);

    [Fact]
    public void Validate_applies_set_to_one_workflow()
    {
        var (code, _, error) = Run("validate", "-w", "driver-logs", "--set", "parse.parser=no_such_parser");
        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.Contains("fbmp has no parser 'no_such_parser'", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Config_show_prints_the_effective_config_with_overrides()
    {
        var (code, output, _) = Run("config", "show", "-w", "driver-logs", "--set", "extract.kind=cab");

        Assert.Equal(ExitCodes.Ok, code);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal("cab", doc.RootElement.GetProperty("extract").GetProperty("kind").GetString());
        Assert.True(doc.RootElement.GetProperty("parse").GetProperty("options").GetProperty("lineNumbers").GetBoolean());
    }

    [Fact]
    public void Config_show_never_expands_env_references()
    {
        var (_, output, _) = Run("config", "show");
        Assert.Contains("${env:FBMCP_AUDIT_KEY}", output, StringComparison.Ordinal);
        Assert.DoesNotContain(_env["FBMCP_AUDIT_KEY"], output, StringComparison.Ordinal);
    }

    [Fact]
    public void Config_show_sources_names_the_layer_of_each_value()
    {
        var (_, output, _) = Run("config", "show", "-w", "driver-logs", "--sources", "--set", "extract.ioMode=map");
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Contains(lines, l => l.StartsWith("extract.ioMode ", StringComparison.Ordinal) && l.TrimEnd().EndsWith("cli", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("extract.kind ", StringComparison.Ordinal) && l.TrimEnd().EndsWith("file", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("extract.match.caseSensitive ", StringComparison.Ordinal) && l.TrimEnd().EndsWith("defaults", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("instance")]
    [InlineData("workflow")]
    public void Config_schema_prints_a_json_schema(string which)
    {
        var (code, output, _) = Run("config", "schema", which);
        Assert.Equal(ExitCodes.Ok, code);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", doc.RootElement.GetProperty("$schema").GetString());
    }

    [Fact]
    public void Workflow_snapshot_history_and_list()
    {
        var first = Run("workflow", "snapshot", "driver-logs");
        var second = Run("workflow", "snapshot", "driver-logs");
        var history = Run("workflow", "history", "driver-logs");
        var list = Run("workflow", "list");

        Assert.Contains("recorded r1", first.Out, StringComparison.Ordinal);
        Assert.Contains("unchanged, r1", second.Out, StringComparison.Ordinal);
        Assert.StartsWith("r1 ", history.Out, StringComparison.Ordinal);
        Assert.Contains("local", history.Out, StringComparison.Ordinal);
        Assert.Contains("driver-logs", list.Out, StringComparison.Ordinal);
        Assert.Contains("r1", list.Out, StringComparison.Ordinal);
    }

    private string LogZip()
    {
        string zip = Path.Combine(_root, "setup.zip");
        if (File.Exists(zip)) return zip;
        using var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create);
        using (var w = new StreamWriter(archive.CreateEntry("logs/app.log").Open()))
        {
            w.Write("2026-11-29T10:00:01Z [WARN] io db: timeout after 5s\n2026-11-29T10:00:02Z [INFO] io db: fine\n");
        }
        return zip;
    }

    [Fact]
    public void Run_reports_the_rows_and_records_a_revision()
    {
        var (code, output, error) = Run("run", "-w", "driver-logs", "-a", LogZip());

        Assert.True(code == ExitCodes.Ok, error);
        Assert.Contains("succeeded", output, StringComparison.Ordinal);
        Assert.Contains("1 row(s) reported", output, StringComparison.Ordinal);
        Assert.Contains("driver-logs r1", output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_root, "workflows", "out", "report.db")));
        Assert.Single(Directory.GetDirectories(Path.Combine(_root, "work", "runs")));
    }

    [Fact]
    public void Run_json_prints_the_result()
    {
        var (code, output, _) = Run("run", "-w", "driver-logs", "-a", LogZip(), "--json");

        Assert.Equal(ExitCodes.Ok, code);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal("succeeded", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("report").GetProperty("rowsOut").GetInt32());
    }

    [Fact]
    public void Run_with_a_missing_archive_exits_1()
    {
        var (code, _, error) = Run("run", "-w", "driver-logs", "-a", Path.Combine(_root, "nope.zip"));
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("does not exist", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_with_an_invalid_workflow_exits_2()
    {
        // Caught by the checks without native code...
        Assert.Equal(ExitCodes.InvalidConfig, Run("run", "-w", "driver-logs", "-a", LogZip(), "--set", "extract.context.maxCpuPercent=200").Code);

        // ...and by the native checks, before anything is read.
        var (code, _, error) = Run("run", "-w", "driver-logs", "-a", LogZip(), "--set", "parse.parser=no_such_parser");
        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.Contains("no_such_parser", error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "work", "runs")));
    }

    [Fact]
    public void Run_with_a_cancelled_token_exits_130()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = CliApp.Run(["run", "-w", "driver-logs", "-a", LogZip(), "--config", Config], output, error, _env, cts.Token);
        Assert.Equal(ExitCodes.Cancelled, code);
    }

    private string AuditDir => Path.Combine(_root, "audit");

    private List<JsonDocument> AuditEntries() =>
        Directory.GetFiles(AuditDir, "*.ndjson").Order(StringComparer.Ordinal)
            .SelectMany(File.ReadAllLines).Select(l => JsonDocument.Parse(l)).ToList();

    private static string Type(JsonDocument d) => d.RootElement.GetProperty("type").GetString()!;

    [Fact]
    public void A_run_is_recorded_in_the_audit_trail_and_verifies()
    {
        var (_, output, _) = Run("run", "-w", "driver-logs", "-a", LogZip(), "--json");
        string runId = JsonDocument.Parse(output).RootElement.GetProperty("runId").GetString()!;

        var types = AuditEntries().Select(Type).ToList();
        Assert.Equal(
            ["license.checked", "command.started", "config.validated", "workflow.revision.recorded", "run.started", "archive.checked",
             "terminal.resolved", "stage.started", "stage.finished", "stage.finished", "run.files", "run.finished", "command.finished"],
            types);

        var (code, verified, _) = Run("audit", "verify");
        Assert.True(code == ExitCodes.Ok, verified);
        Assert.Contains("ok, 13 entries", verified, StringComparison.Ordinal);
        Assert.Contains("signatures checked", verified, StringComparison.Ordinal);

        var (exportCode, export, _) = Run("audit", "export", "--run", runId);
        Assert.Equal(ExitCodes.Ok, exportCode);
        using var doc = JsonDocument.Parse(export);
        Assert.True(doc.RootElement.GetProperty("trailVerified").GetBoolean());
        Assert.Equal("logs/app.log", doc.RootElement.GetProperty("files")[0].GetProperty("path").GetString());
    }

    [Fact]
    public void Audit_verify_fails_when_an_entry_was_changed()
    {
        Run("run", "-w", "driver-logs", "-a", LogZip());
        string day = Directory.GetFiles(AuditDir, "*.ndjson").Single();
        string[] lines = File.ReadAllLines(day);
        lines[5] = lines[5].Replace("\"size\":", "\"size\":1", StringComparison.Ordinal);
        File.WriteAllLines(day, lines);

        var (code, output, error) = Run("audit", "verify");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("BROKEN", output, StringComparison.Ordinal);
        Assert.Contains(":6 (seq 6)", error, StringComparison.Ordinal);

        // The broken trail is not extended: the next run stops.
        File.WriteAllLines(day, lines.Take(3));
        var (runCode, _, runError) = Run("run", "-w", "driver-logs", "-a", LogZip());
        Assert.Equal(ExitCodes.Failed, runCode);
        Assert.Contains("audit trail", runError, StringComparison.Ordinal);
    }

    [Fact]
    public void A_refused_run_is_recorded_too()
    {
        var (code, _, _) = Run("run", "-w", "driver-logs", "-a", LogZip(), "--set", "parse.parser=no_such_parser");
        Assert.Equal(ExitCodes.InvalidConfig, code);

        List<JsonDocument> entries = AuditEntries();
        JsonElement validated = entries.Single(e => Type(e) == "config.validated").RootElement.GetProperty("data");
        Assert.Equal(1, validated.GetProperty("errors").GetInt32());
        Assert.Contains("parse.parser (cli)", validated.GetProperty("overrides").EnumerateArray().Select(o => o.GetString()));
        Assert.Equal(2, entries.Single(e => Type(e) == "command.finished").RootElement.GetProperty("data").GetProperty("exitCode").GetInt32());
        Assert.DoesNotContain(entries, e => Type(e) == "run.started");
    }

    [Fact]
    public void A_changed_workflow_is_recorded_with_its_changes()
    {
        Run("workflow", "snapshot", "driver-logs");
        string file = Path.Combine(_root, "workflows", "driver-logs.json");
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"zip\"", "\"cab\"", StringComparison.Ordinal));
        Run("workflow", "snapshot", "driver-logs");

        JsonElement second = AuditEntries().Where(e => Type(e) == "workflow.revision.recorded").Last().RootElement.GetProperty("data");
        Assert.Equal(2, second.GetProperty("revision").GetInt32());
        Assert.Equal(1, second.GetProperty("previousRevision").GetInt32());
        JsonElement change = second.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("path").GetString() == "extract.kind");
        Assert.Equal("zip", change.GetProperty("old").GetString());
        Assert.Equal("cab", change.GetProperty("new").GetString());
    }

    [Fact]
    public void Commands_that_change_state_need_the_audit_key()
    {
        _env.Remove("FBMCP_AUDIT_KEY");
        Assert.Equal(ExitCodes.InvalidConfig, Run("workflow", "snapshot", "driver-logs").Code);
        Assert.Equal(ExitCodes.InvalidConfig, Run("run", "-w", "driver-logs", "-a", LogZip()).Code);
        Assert.False(Directory.Exists(Path.Combine(_root, "work")));
    }

    [Fact]
    public void An_unsigned_trail_says_so()
    {
        _env.Remove("FBMCP_AUDIT_KEY");
        Run("validate", "--set", "x=1", "-w", "driver-logs"); // Not audited: the instance is invalid without a key.
        File.WriteAllText(Config, """{ "instanceId": "example-01", "audit": { "allowUnsigned": true }, "workflowsDir": "./workflows" }""");

        Assert.Equal(ExitCodes.Ok, Run("workflow", "snapshot", "driver-logs").Code);
        Assert.Equal("audit.unsigned", Type(AuditEntries()[0]));
        var (_, _, notes) = Run("audit", "verify");
        Assert.Contains("not signed", notes, StringComparison.Ordinal);
    }

    private void EditConfig(string from, string to)
    {
        string text = File.ReadAllText(Config);
        Assert.Contains(from, text, StringComparison.Ordinal);
        File.WriteAllText(Config, text.Replace(from, to, StringComparison.Ordinal));
    }

    private static string Today => DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [Fact]
    public void Cycle_runs_every_workflow_then_backs_the_archives_up()
    {
        File.Delete(Path.Combine(_root, "workflows", "always-on-gentrace.json"));
        string zip = LogZip();

        var (code, output, error) = Run("cycle", "-a", zip, "--json");

        Assert.True(code == ExitCodes.Ok, error + output);
        using var doc = JsonDocument.Parse(output);
        string cycleId = doc.RootElement.GetProperty("cycleId").GetString()!;
        Assert.Equal("example-01", doc.RootElement.GetProperty("instanceId").GetString());
        Assert.Equal("driver-logs", doc.RootElement.GetProperty("runs")[0].GetProperty("workflowId").GetString());
        string copy = Path.Combine(_root, "backup", Today, cycleId, "setup.zip");
        Assert.True(File.Exists(copy));
        Assert.True(File.Exists(zip)); // The example's backup.mode is copy.

        var types = AuditEntries().Select(Type).ToList();
        Assert.Contains("cycle.started", types);
        Assert.Contains("terminal.resolved", types);
        Assert.Contains("archive.backed_up", types);
        Assert.Contains("cycle.finished", types);
        Assert.Equal("command.finished", types[^1]);
        var (verifyCode, verified, _) = Run("audit", "verify");
        Assert.True(verifyCode == ExitCodes.Ok, verified);

        var report = Path.Combine(_root, "workflows", "out", "report.db");
        Assert.True(File.Exists(report));
    }

    [Fact]
    public void A_cycle_puts_archives_that_failed_in_one_workflow_into_failed()
    {
        // always-on-gentrace reads CABs: a file that starts like a CAB but is not one fails there.
        string broken = Path.Combine(_root, "broken.cab");
        File.WriteAllBytes(broken, [.. "MSCF"u8, .. new byte[64]]);
        var (code, output, error) = Run("cycle", "-a", broken);

        Assert.True(code is ExitCodes.PartialSuccess or ExitCodes.Failed, error + output);
        string failed = Path.Combine(_root, "backup", "failed", Today);
        Assert.Single(Directory.EnumerateFiles(failed, "broken.cab", SearchOption.AllDirectories));
        Assert.Contains("(failed)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cycle_gives_an_archive_only_to_the_workflows_of_its_type()
    {
        // A ZIP goes to driver-logs (zip) and not to always-on-gentrace (cab), so nothing fails.
        var (code, output, error) = Run("cycle", "-a", LogZip());

        Assert.True(code == ExitCodes.Ok, error + output);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "backup", Today), "setup.zip", SearchOption.AllDirectories));
    }

    [Fact]
    public void Cycle_without_archives_needs_an_input_folder() =>
        Assert.Equal(ExitCodes.InvalidConfig, Run("cycle").Code);

    [Fact]
    public void Cycle_takes_the_input_folder_and_moves_the_archives()
    {
        File.Delete(Path.Combine(_root, "workflows", "always-on-gentrace.json"));
        string inbox = Path.Combine(_root, "inbox");
        Directory.CreateDirectory(inbox);
        string zip = Path.Combine(inbox, "setup.zip");
        File.Move(LogZip(), zip);
        File.SetLastWriteTimeUtc(zip, DateTime.UtcNow.AddMinutes(-5));
        EditConfig("\"inputDir\": null", "\"inputDir\": \"./inbox\"");
        EditConfig("\"mode\": \"copy\"", "\"mode\": \"move\"");

        var (code, output, error) = Run("cycle");

        Assert.True(code == ExitCodes.Ok, error + output);
        Assert.False(File.Exists(zip));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "backup", Today), "setup.zip", SearchOption.AllDirectories));
        Assert.Contains("no archives to process", Run("cycle").Out, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_instances_cannot_share_a_folder()
    {
        Assert.Equal(ExitCodes.Ok, Run("workflow", "snapshot", "driver-logs").Code);
        File.WriteAllText(Path.Combine(_root, "other.json"), """
            { "instanceId": "example-02", "audit": { "hmacKey": "${env:FBMCP_AUDIT_KEY}" },
              "runtime": { "workDir": "./work2" }, "backup": { "dir": "./backup2" } }
            """);

        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = CliApp.Run(["workflow", "snapshot", "driver-logs", "--config", Path.Combine(_root, "other.json")], output, error, _env);

        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.Contains("belongs to instance 'example-01'", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("audit.dir", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Serve_without_remote_or_cycles_has_nothing_to_do()
    {
        var (code, _, error) = Run("serve");
        Assert.Equal(ExitCodes.InvalidConfig, code);
        Assert.Contains("nothing to serve", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Serve_runs_scheduled_cycles_without_the_remote_api()
    {
        File.Delete(Path.Combine(_root, "workflows", "always-on-gentrace.json"));
        string inbox = Path.Combine(_root, "inbox");
        Directory.CreateDirectory(inbox);
        string zip = Path.Combine(inbox, "setup.zip");
        File.Move(LogZip(), zip);
        File.SetLastWriteTimeUtc(zip, DateTime.UtcNow.AddMinutes(-5));
        EditConfig("\"inputDir\": null", "\"inputDir\": \"./inbox\"");
        EditConfig("\"intervalSec\": 0", "\"intervalSec\": 3600");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var output = new StringWriter();
        using var error = new StringWriter();
        Task<int> serve = Task.Run(() => CliApp.Run(["serve", "--config", Config], output, error, _env, cts.Token));
        string backup = Path.Combine(_root, "backup", Today);
        while (!(Directory.Exists(backup) && Directory.EnumerateFiles(backup, "setup.zip", SearchOption.AllDirectories).Any())
               && !serve.IsCompleted && !cts.IsCancellationRequested)
        {
            await Task.Delay(50);
        }
        await cts.CancelAsync();
        int code = await serve;

        Assert.True(code == ExitCodes.Ok, error.ToString());
        Assert.Single(Directory.EnumerateFiles(backup, "setup.zip", SearchOption.AllDirectories));
        Assert.Contains("serving cycles as example-01", error.ToString(), StringComparison.Ordinal);
        Assert.Contains(AuditEntries(), d => Type(d) == "cycle.finished" && d.RootElement.GetProperty("actor").GetString() == "schedule");
    }

    [Fact]
    public void A_bad_workflow_id_is_rejected() =>
        Assert.Equal(ExitCodes.InvalidConfig, Run("workflow", "history", "../etc").Code);

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "fbmcp-w.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("fbmcp-w.slnx not found");
    }
}
