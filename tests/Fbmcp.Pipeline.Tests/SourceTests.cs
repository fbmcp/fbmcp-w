// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline.Tests;

/// <summary>Workflows that read a source instead of archives (docs/features/sources.md).</summary>
public sealed class SourceTests
{
    private static LoadedConfig<WorkflowConfig> SourceWorkflow(Fixture f, string source, string id = "src", string filter = "",
        IReadOnlyDictionary<string, string>? env = null, string reporters = """[ { "type": "csv", "path": "out/report.csv" } ]""")
    {
        string json = $$"""
            {
              "schemaVersion": 10,
              "id": "{{id}}",
              "source": {{source}},
              "parse": { {{filter}} },
              "report": { "attributes": [ "level", "msg" ], "reporters": {{reporters}} }
            }
            """;
        string file = Path.Combine(f.Root, "workflows", id + ".json");
        File.WriteAllText(file, json);
        LoadedConfig<WorkflowConfig> loaded = ConfigLoader.LoadWorkflow(file, new LoadOptions { Environment = env ?? new Dictionary<string, string>() });
        Assert.False(loaded.HasErrors, string.Join("; ", loaded.Issues));
        return loaded;
    }

    private static RunResult Run(Fixture f, LoadedConfig<WorkflowConfig> wf, ISourceCursorStore? cursors = null) =>
        WorkflowRunner.Run(new RunRequest
        {
            Workflow = wf,
            Archives = [],
            WorkDir = f.WorkDir,
            InstanceId = "test",
            Cursors = cursors,
        }, CancellationToken.None);

    private static string Sqlite(Fixture f, params string[] sql)
    {
        string db = f.Input("events.db");
        using var p = Process.Start(new ProcessStartInfo("sqlite3", [db]) { RedirectStandardInput = true, RedirectStandardError = true })!;
        p.StandardInput.Write(string.Join(";\n", sql) + ";\n");
        p.StandardInput.Close();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
        return db;
    }

    private static string DbSource(string db, string extra = "") => $$"""
        {
          "kind": "db",
          "terminal": "T1",
          "db": { "driver": "sqlite", "connection": "{{db}}", "table": "events", "columns": [ "id", "ts", "level", "msg" ],
                  "timeColumn": "ts", "cursorColumn": "id"{{extra}} }
        }
        """;

    [Fact]
    public void A_database_table_is_reported_and_the_next_run_reads_only_new_rows()
    {
        using var f = new Fixture();
        string db = Sqlite(f,
            "CREATE TABLE events (id INTEGER PRIMARY KEY, ts INTEGER, level TEXT, msg TEXT)",
            "INSERT INTO events VALUES (1, 1795000000, 'ERROR', 'disk full'), (2, 1795000060, 'INFO', 'ok'), (3, 1795000120, 'WARN', 'slow')");
        LoadedConfig<WorkflowConfig> wf = SourceWorkflow(f, DbSource(db));

        RunResult first = Run(f, wf);
        Assert.True(first.Status == RunStatus.Succeeded, first.Error);
        Assert.Equal(3, f.CsvTable().Count);
        Assert.Contains(f.CsvTable(), r => r["level"] == "ERROR" && r["msg"] == "disk full");
        Assert.Equal("db", first.Source!.Kind);
        Assert.Equal("sqlite:" + db, first.Source.Name);
        Assert.False(first.Source.Resumed);
        Assert.True(first.Source.CursorSaved);
        Assert.True(File.Exists(Path.Combine(f.WorkDir, "cursors", "src.json")));

        Sqlite(f, "INSERT INTO events VALUES (4, 1795000180, 'ERROR', 'disk full again')");
        RunResult second = Run(f, wf);
        Assert.True(second.Status == RunStatus.Succeeded, second.Error);
        Assert.True(second.Source!.Resumed);
        Assert.Equal(1UL, second.Source.RecordsSeen);
        Assert.Equal("disk full again", Assert.Single(f.CsvTable())["msg"]);
    }

    [Fact]
    public void A_duckdb_file_is_read_like_any_database()
    {
        using var f = new Fixture();
        string db = f.Input("events.duckdb");
        Cli("duckdb", [db], "CREATE TABLE events (id BIGINT, ts TIMESTAMP, level VARCHAR, msg VARCHAR);"
            + "INSERT INTO events VALUES (1, '2026-11-18 10:00:00', 'ERROR', 'disk full'), (2, '2026-11-18 10:01:00', 'INFO', 'ok');");
        LoadedConfig<WorkflowConfig> wf = SourceWorkflow(f, DbSource(db).Replace("\"sqlite\"", "\"duckdb\""));
        ReadsThenResumes(f, wf, "duckdb:" + db, () => Cli("duckdb", [db], "INSERT INTO events VALUES (3, '2026-11-18 10:02:00', 'WARN', 'slow');"));
    }

    /// <summary>Two rows, then <paramref name="insert"/> adds id 3 ("slow"), which is all the second run reads.</summary>
    private static void ReadsThenResumes(Fixture f, LoadedConfig<WorkflowConfig> wf, string name, Action insert)
    {
        RunResult first = Run(f, wf);
        Assert.True(first.Status == RunStatus.Succeeded, first.Error);
        Assert.Equal(name, first.Source!.Name);
        Assert.Equal(0UL, first.Source.BadTimes);
        Assert.Contains(f.CsvTable(), r => r["level"] == "ERROR" && r["msg"] == "disk full");
        Assert.Equal(2, f.CsvTable().Count);
        insert();
        RunResult second = Run(f, wf);
        Assert.True(second.Status == RunStatus.Succeeded, second.Error);
        Assert.True(second.Source!.Resumed);
        Assert.Equal(1UL, second.Source.RecordsSeen);
        Assert.Equal("slow", Assert.Single(f.CsvTable())["msg"]);
    }

    private static void Cli(string tool, string[] args, string input)
    {
        using var p = Process.Start(new ProcessStartInfo(tool, args) { RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true })!;
        p.StandardInput.Write(input);
        p.StandardInput.Close();
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, output);
    }

    [Fact]
    public void A_changed_source_drops_its_old_cursor()
    {
        using var f = new Fixture();
        string db = Sqlite(f,
            "CREATE TABLE events (id INTEGER PRIMARY KEY, ts INTEGER, level TEXT, msg TEXT)",
            "INSERT INTO events VALUES (1, 1795000000, 'ERROR', 'a'), (2, 1795000060, 'INFO', 'b')");
        Assert.Equal(RunStatus.Succeeded, Run(f, SourceWorkflow(f, DbSource(db))).Status);

        // Another table: the cursor of the first one must not skip its rows.
        Sqlite(f, "CREATE TABLE events2 AS SELECT * FROM events");
        RunResult other = Run(f, SourceWorkflow(f, DbSource(db).Replace("\"events\"", "\"events2\"")));
        Assert.True(other.Status == RunStatus.Succeeded, other.Error);
        Assert.False(other.Source!.Resumed);
        Assert.Equal(2UL, other.Source.RecordsSeen);
    }

    [Fact]
    public void Another_api_query_is_another_source()
    {
        var spec = new Fbmcp.Config.Model.SourceConfig
        {
            Kind = SourceKind.Api,
            Terminal = "T1",
            Api = new ApiSourceConfig { Url = "https://api.test/events?team=a", CursorField = "/id", IdField = "/id" },
        };
        var other = spec with { Api = spec.Api with { Url = "https://api.test/events?team=b" } };
        (string nameA, _, string a) = SourceRunner.Identify(spec, spec);
        (string nameB, _, string b) = SourceRunner.Identify(other, other);
        Assert.Equal(nameA, nameB);
        Assert.Equal("https://api.test/events", nameA);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void A_failed_reporter_fails_the_run_and_keeps_the_cursor()
    {
        using var f = new Fixture();
        string db = Sqlite(f,
            "CREATE TABLE events (id INTEGER PRIMARY KEY, ts INTEGER, level TEXT, msg TEXT)",
            "INSERT INTO events VALUES (1, 1795000000, 'ERROR', 'a')");
        Assert.Equal(RunStatus.Succeeded, Run(f, SourceWorkflow(f, DbSource(db))).Status);
        string cursor = File.ReadAllText(Path.Combine(f.WorkDir, "cursors", "src.json"));
        Sqlite(f, "INSERT INTO events VALUES (2, 1795000060, 'ERROR', 'b')");

        LoadedConfig<WorkflowConfig> wf = SourceWorkflow(f, DbSource(db), reporters:
            """[ { "type": "http", "url": "http://127.0.0.1:9/ingest", "timeout_ms": 500, "retry": { "max": 0 }, "on_failure": "fail" } ]""");
        RunResult r = Run(f, wf);
        Assert.Equal(RunStatus.Failed, r.Status);
        Assert.False(r.Source!.CursorSaved);
        Assert.Equal(cursor, File.ReadAllText(Path.Combine(f.WorkDir, "cursors", "src.json")));
    }

    [Fact]
    public void Many_batches_arrive_whole_and_in_order()
    {
        using var f = new Fixture();
        const int rows = 50_000;
        string db = Sqlite(f,
            "CREATE TABLE events (id INTEGER PRIMARY KEY, ts INTEGER, level TEXT, msg TEXT)",
            $"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {rows}) " +
            "INSERT INTO events SELECT i, 1795000000 + i, CASE WHEN i % 3 = 0 THEN 'ERROR' ELSE 'INFO' END, 'message ' || i FROM n");
        LoadedConfig<WorkflowConfig> wf = SourceWorkflow(f, DbSource(db).Replace(", \"cursorColumn\": \"id\"", ""));
        for (int run = 0; run < 3; run++)
        {
            RunResult r = Run(f, wf);
            Assert.True(r.Status == RunStatus.Succeeded, r.Error);
            List<Dictionary<string, string>> table = f.CsvTable();
            Assert.Equal(rows, table.Count);
            for (int i = 0; i < rows; i++)
            {
                int id = i + 1;
                Assert.Equal("message " + id, table[i]["msg"]);
                Assert.Equal(id % 3 == 0 ? "ERROR" : "INFO", table[i]["level"]);
            }
        }
    }

    [Fact]
    public void A_failed_read_fails_the_run_and_keeps_the_cursor()
    {
        using var f = new Fixture();
        string db = Sqlite(f,
            "CREATE TABLE events (id INTEGER PRIMARY KEY, ts INTEGER, level TEXT, msg TEXT)",
            "INSERT INTO events VALUES (1, 1795000000, 'ERROR', 'a')");
        Assert.Equal(RunStatus.Succeeded, Run(f, SourceWorkflow(f, DbSource(db))).Status);
        string cursor = File.ReadAllText(Path.Combine(f.WorkDir, "cursors", "src.json"));

        RunResult failed = Run(f, SourceWorkflow(f, DbSource(db).Replace("\"events\"", "\"missing\"")));
        Assert.Equal(RunStatus.Failed, failed.Status);
        Assert.NotNull(failed.Error);
        Assert.False(failed.Source!.CursorSaved);
        Assert.Equal(cursor, File.ReadAllText(Path.Combine(f.WorkDir, "cursors", "src.json")));
    }

    [Fact]
    public void The_filter_keeps_only_matching_rows()
    {
        using var f = new Fixture();
        string db = Sqlite(f,
            "CREATE TABLE events (id INTEGER PRIMARY KEY, ts INTEGER, level TEXT, msg TEXT)",
            "INSERT INTO events VALUES (1, 1795000000, 'ERROR', 'a'), (2, 1795000060, 'INFO', 'b'), (3, 1795000120, 'ERROR', 'c')");
        LoadedConfig<WorkflowConfig> wf = SourceWorkflow(f, DbSource(db),
            filter: """ "filter": { "attribute": "level", "equals": "ERROR" } """);
        RunResult r = Run(f, wf);
        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal(3UL, r.Source!.RecordsSeen);
        Assert.Equal(2UL, r.Source.RecordsMatched);
        Assert.All(f.CsvTable(), row => Assert.Equal("ERROR", row["level"]));
    }

    private sealed class BusyStore : ISourceCursorStore
    {
        public ISourceClaim Claim(string workflowId, string fingerprint, string runId) =>
            throw new SourceBusyException("another agent is reading this source");
    }

    [Fact]
    public void A_busy_source_is_no_run_at_all()
    {
        using var f = new Fixture();
        string db = Sqlite(f, "CREATE TABLE events (id INTEGER PRIMARY KEY, ts INTEGER, level TEXT, msg TEXT)");
        LoadedConfig<WorkflowConfig> wf = SourceWorkflow(f, DbSource(db));
        Assert.Throws<SourceBusyException>(() => Run(f, wf, new BusyStore()));
        Assert.False(Directory.Exists(Path.Combine(f.WorkDir, "runs")), "no run folder, no run.json");
        // The in-process lock was let go: the next read runs.
        Assert.Equal(RunStatus.Succeeded, Run(f, wf).Status);
    }

    [Fact]
    public void A_source_workflow_takes_no_archives()
    {
        using var f = new Fixture();
        string db = Sqlite(f, "CREATE TABLE events (id INTEGER PRIMARY KEY, ts INTEGER, level TEXT, msg TEXT)");
        RunResult r = WorkflowRunner.Run(new RunRequest
        {
            Workflow = SourceWorkflow(f, DbSource(db)),
            Archives = [f.Input("x.zip")],
            WorkDir = f.WorkDir,
            InstanceId = "test",
        }, CancellationToken.None);
        Assert.Equal(RunStatus.Failed, r.Status);
        Assert.Contains("no archives", r.Error);
    }

    [Fact]
    public async Task An_api_is_read_page_by_page_and_secrets_stay_out_of_the_results()
    {
        using var f = new Fixture();
        using var api = new PagedApi(
            """{"data":[{"id":1,"at":"2026-11-29T10:00:00Z","level":"ERROR","msg":"one"}],"next":"p2"}""",
            """{"data":[{"id":2,"at":"2026-11-29T10:01:00Z","level":"INFO","msg":"two"}],"next":null}""");
        Task serving = api.ServeAsync();
        string source = $$"""
            {
              "kind": "api",
              "terminal": "T1",
              "api": {
                "url": "{{api.Url}}events?team=a",
                "headers": { "Authorization": "${env:TEST_API_TOKEN}" },
                "records": "/data",
                "paging": { "kind": "nextToken", "param": "page", "tokenPointer": "/next" },
                "fields": { "level": "/level", "msg": "/msg" },
                "timeField": "/at",
                "cursorField": "/id",
                "idField": "/id"
              }
            }
            """;
        const string token = "Bearer s3cr3t-value";
        RunResult r = Run(f, SourceWorkflow(f, source, env: new Dictionary<string, string> { ["TEST_API_TOKEN"] = token }));
        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Equal(token, api.Authorization);
        Assert.Equal(2U, r.Source!.Pages);
        Assert.Equal(2, f.CsvTable().Count);
        Assert.Equal(api.Url + "events", r.Source.Name);
        // run.json holds the workflow as written: the reference, never the value.
        string record = File.ReadAllText(Path.Combine(r.RunDirectory, "run.json"));
        Assert.DoesNotContain("s3cr3t", record, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t", File.ReadAllText(f.Csv), StringComparison.Ordinal);
        Assert.True(r.Source.CursorSaved);
        api.Dispose();
        await serving;
    }

    [Fact]
    public void The_local_cursor_store_keeps_one_cursor_per_fingerprint()
    {
        string dir = Path.Combine(Path.GetTempPath(), "fbmcp-cursor-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalCursorStore(dir);
            Assert.Null(store.Load("wf", "a"));
            store.Save("wf", "a", "c1", "run1");
            Assert.Equal("c1", store.Load("wf", "a"));
            Assert.Null(store.Load("wf", "b"));
            File.WriteAllText(Path.Combine(dir, "cursors", "wf.json"), "{ not json");
            Assert.Null(store.Load("wf", "a"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>A tiny HTTP server on loopback that answers each request with the next page.</summary>
    private sealed class PagedApi : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string[] _pages;

        public PagedApi(params string[] pages)
        {
            _pages = pages;
            _listener.Start();
        }

        public string? Authorization { get; private set; }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

        public async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using TcpClient client = await _listener.AcceptTcpClientAsync();
                    using NetworkStream stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    string request = await reader.ReadLineAsync() ?? "";
                    for (string? line = await reader.ReadLineAsync(); !string.IsNullOrEmpty(line); line = await reader.ReadLineAsync())
                    {
                        if (line.StartsWith("Authorization: ", StringComparison.OrdinalIgnoreCase)) Authorization = line["Authorization: ".Length..];
                    }
                    string body = request.Contains("page=p2", StringComparison.Ordinal) ? _pages[1] : _pages[0];
                    byte[] bytes = Encoding.UTF8.GetBytes(body);
                    string head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await stream.WriteAsync(bytes);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                // Stopped.
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
