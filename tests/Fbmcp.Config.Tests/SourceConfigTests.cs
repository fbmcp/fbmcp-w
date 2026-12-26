// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Validation;

namespace Fbmcp.Config.Tests;

/// <summary>The source section of a workflow and the instance settings for sources (docs/features/sources.md).</summary>
public sealed class SourceConfigTests : IDisposable
{
    private readonly TestFiles _files = new();

    private static readonly Dictionary<string, string> Env = new()
    {
        ["FBMCP_API_TOKEN"] = "token",
        ["FBMCP_AUDIT_KEY"] = "audit-key-0123456789abcdef0123456789",
        ["API_TOKEN"] = "Bearer abc",
        ["PG_PASSWORD"] = "pw",
    };

    public void Dispose() => _files.Dispose();

    private static string Api(string api = "", string extra = "") => $$"""
        { "kind": "api", "terminal": "T1", "api": { "url": "https://api.example.test/v1/events", "records": "/data" {{api}} } {{extra}} }
        """;

    private static string Db(string connection, string driver = "postgres", string db = "") => $$"""
        { "kind": "db", "terminal": "T1", "db": { "driver": "{{driver}}", "connection": "{{connection}}", "table": "events" {{db}} } }
        """;

    private LoadedConfig<WorkflowConfig> Load(string source, string extra = "")
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", TestFiles.MinimalWorkflow(
            parse: "{ }", extra: $$""", "source": {{source}} {{extra}}"""), new LoadOptions { Environment = Env });
        Assert.False(wf.Config is null, string.Join("; ", wf.Issues));
        return wf;
    }

    private List<ConfigIssue> Validate(string source, string extra = "")
    {
        LoadedConfig<WorkflowConfig> wf = Load(source, extra);
        return [.. wf.Issues, .. ConfigValidator.ValidateWorkflow(wf)];
    }

    private static void HasError(IEnumerable<ConfigIssue> issues, string path, string? text = null) =>
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Path == path
                                     && (text is null || i.Message.Contains(text, StringComparison.Ordinal)));

    private static void NoErrors(IEnumerable<ConfigIssue> issues) =>
        Assert.DoesNotContain(issues, i => i.Severity == IssueSeverity.Error);

    private LoadedConfig<InstanceConfig> Instance(string runtime)
    {
        string path = _files.Write("fbmcp.json", $$"""
            {
              "instanceId": "agent-1",
              "runtime": { "allowedInputRoots": [ "./in" ] {{runtime}} },
              "audit": { "hmacKey": "${env:FBMCP_AUDIT_KEY}" },
              "remote": { "enabled": true, "baseUrl": "https://api.example.test",
                          "auth": { "token": "${env:FBMCP_API_TOKEN}" }, "workflows": [ "wf" ] }
            }
            """);
        return ConfigLoader.LoadInstance(path, new LoadOptions { Environment = Env });
    }

    private IReadOnlyList<ConfigIssue> Check(string runtime, string source)
    {
        LoadedConfig<InstanceConfig> instance = Instance(runtime);
        Assert.False(instance.HasErrors, string.Join("; ", instance.Issues));
        return WorkflowPolicy.From(instance)!.Check(Load(source));
    }

    [Fact]
    public void A_plain_api_source_is_valid() => NoErrors(Validate(Api()));


    [Fact]
    public void The_kind_needs_its_own_section()
    {
        HasError(Validate("""{ "kind": "api", "terminal": "T1" }"""), "source.api");
        HasError(Validate("""{ "kind": "db", "terminal": "T1" }"""), "source.db");
    }

    [Fact]
    public void A_schedule_is_at_least_a_minute() =>
        HasError(Validate(Api(extra: """, "schedule": { "intervalSec": 10 }""")), "source.schedule.intervalSec");

    [Theory]
    [InlineData("""{ "dayOfMonth": 0 }""", "source.schedule.dayOfMonth")]
    [InlineData("""{ "dayOfMonth": 29 }""", "source.schedule.dayOfMonth")]
    [InlineData("""{ "dayOfMonth": 1, "intervalSec": 3600 }""", "source.schedule")]
    [InlineData("{ }", "source.schedule")]
    public void A_schedule_is_an_interval_or_a_day_that_every_month_has(string schedule, string path) =>
        HasError(Validate(Api(extra: $", \"schedule\": {schedule}")), path);

    [Fact]
    public void A_schedule_with_a_day_of_the_month_is_valid() =>
        Assert.DoesNotContain(Validate(Api(extra: """, "schedule": { "dayOfMonth": 1 }""")), i => i.Path?.StartsWith("source.schedule", StringComparison.Ordinal) == true);

    [Theory]
    [InlineData("2026-12-25T01:40:11Z", "2027-01-01T00:00:00Z")]
    [InlineData("2026-12-26T07:51:20Z", "2027-01-01T00:00:00Z")]
    [InlineData("2027-01-01T03:20:00Z", "2027-02-01T00:00:00Z")]
    [InlineData("2027-01-01T00:00:00Z", "2027-02-01T00:00:00Z")]
    [InlineData("2027-02-01T02:00:00+04:00", "2027-02-01T00:00:00Z")]
    public void Sources_read_on_different_days_are_due_together(string read, string due) =>
        Assert.Equal(DateTimeOffset.Parse(due, null), new SourceScheduleConfig { DayOfMonth = 1 }.DueAfter(DateTimeOffset.Parse(read, null)));

    [Fact]
    public void A_cursor_needs_an_id()
    {
        HasError(Validate(Api(""", "cursorField": "/id" """)), "source.api.idField");
    }

    [Fact]
    public void Api_urls_and_pointers_are_checked()
    {
        HasError(Validate(Api().Replace("https://api.example.test", "https://u:p@api.example.test")), "source.api.url", "user or password");
        HasError(Validate(Api(""", "fields": { "a": "a" } """)), "source.api.fields.a");
        HasError(Validate(Api(""", "paging": { "kind": "nextToken", "param": "page" } """)), "source.api.paging.tokenPointer");
    }

    [Fact]
    public void A_database_needs_one_of_table_and_query()
    {
        NoErrors(Validate(Db("host=db port=5432 dbname=app")));
        HasError(Validate(Db("host=db", db: """, "query": "SELECT 1" """)), "source.db");
        HasError(Validate(Db("x", driver: "oracle")), "source.db.driver");
    }

    [Fact]
    public void In_remote_mode_the_api_host_must_be_listed()
    {
        HasError(Check("", Api()), "source.api.url", "runtime.allowedApiHosts");
        Assert.Empty(Check(""", "allowedApiHosts": [ "api.example.test" ]""", Api()));
        HasError(Check(""", "allowedApiHosts": [ "api.example.test:8443" ]""", Api()), "source.api.url");
    }

    [Fact]
    public void In_remote_mode_plain_http_must_be_listed_too()
    {
        string http = Api().Replace("https://", "http://");
        HasError(Check(""", "allowedApiHosts": [ "api.example.test" ]""", http), "source.api.url", "allowedHttpApiHosts");
        Assert.Empty(Check(""", "allowedApiHosts": [ "api.example.test" ], "allowedHttpApiHosts": [ "api.example.test" ]""", http));
    }

    [Fact]
    public void In_remote_mode_secrets_come_from_the_environment()
    {
        const string hosts = """, "allowedApiHosts": [ "api.example.test" ], "allowedEnv": [ "API_TOKEN" ]""";
        HasError(Check(hosts, Api(""", "headers": { "Authorization": "Bearer abc" } """)), "source.api.headers.Authorization");
        Assert.Empty(Check(hosts, Api(""", "headers": { "Authorization": "${env:API_TOKEN}" } """)));
        HasError(Check(hosts, Api(""", "query": { "api_key": "abc" } """)), "source.api.query.api_key");
        HasError(Check(hosts, Api().Replace("/v1/events", "/v1/events?token=abc")), "source.api.url", "looks like a secret");
    }

    [Fact]
    public void In_remote_mode_a_database_must_be_listed()
    {
        const string allowed = """, "allowedConnections": [ "db.internal:5432" ], "allowedEnv": [ "PG_PASSWORD" ]""";
        Assert.Empty(Check(allowed, Db("host=db.internal dbname=app password=${env:PG_PASSWORD}")));
        HasError(Check(allowed, Db("host=other dbname=app")), "source.db.connection", "allowedConnections");
        HasError(Check(allowed, Db("host=db.internal,other dbname=app")), "source.db.connection", "'other:5432'");
        HasError(Check(allowed, Db("dbname=app")), "source.db.connection", "must set host");
        HasError(Check(allowed, Db("host=db.internal passfile=/tmp/x")), "source.db.connection", "passfile");
        HasError(Check(allowed, Db("host=db.internal password=pw")), "source.db.connection", "password");
        Assert.Empty(Check(allowed, Db("postgresql://db.internal:5432/app")));
    }

    [Fact]
    public void In_remote_mode_a_sqlite_file_must_be_under_an_input_root()
    {
        HasError(Check("", Db("/etc/app.db", driver: "sqlite")), "source.db.connection", "allowedInputRoots");
        Directory.CreateDirectory(Path.Combine(_files.Root, "in"));
        Assert.Empty(Check("", Db(Path.Combine(_files.Root, "in", "app.db"), driver: "sqlite")));
    }

    [Fact]
    public void In_remote_mode_a_mysql_or_sql_server_host_must_be_listed()
    {
        const string allowed = """, "allowedConnections": [ "db.internal:3306", "sql.internal:1433" ], "allowedEnv": [ "DB_PASSWORD" ]""";
        Assert.Empty(Check(allowed, Db("host=db.internal user=r password=${env:DB_PASSWORD}", driver: "mysql")));
        HasError(Check(allowed, Db("host=db.internal port=3307", driver: "mysql")), "source.db.connection", "'db.internal:3307'");
        HasError(Check(allowed, Db("user=r", driver: "mysql")), "source.db.connection", "must set host");
        HasError(Check(allowed, Db("host=db.internal password=pw", driver: "mysql")), "source.db.connection", "password");
        Assert.Empty(Check(allowed, Db("Server=sql.internal;Database=shop;UID=r;PWD=${env:DB_PASSWORD}", driver: "sqlserver")));
        Assert.Empty(Check(allowed, Db("Server=tcp:sql.internal,1433;Database=shop", driver: "sqlserver")));
        HasError(Check(allowed, Db("Server=sql.internal,1434", driver: "sqlserver")), "source.db.connection", "'sql.internal:1434'");
        HasError(Check(allowed, Db("Server=sql.internal;PWD={pw}", driver: "sqlserver")), "source.db.connection", "password");
        HasError(Check(allowed, Db(@"Server=sql.internal\\inst", driver: "sqlserver")), "source.db.connection", "name the port");
        HasError(Check(allowed, Db("Database=shop", driver: "sqlserver")), "source.db.connection", "must set server");
    }

    [Fact]
    public void In_remote_mode_a_duckdb_file_must_be_under_an_input_root()
    {
        HasError(Check("", Db("/etc/app.duckdb", driver: "duckdb")), "source.db.connection", "allowedInputRoots");
        Directory.CreateDirectory(Path.Combine(_files.Root, "in"));
        Assert.Empty(Check("", Db(Path.Combine(_files.Root, "in", "app.duckdb"), driver: "duckdb")));
    }

    [Fact]
    public void A_sql_server_query_cannot_start_with_with()
    {
        static string Query(string driver, string conn, string query) => $$"""
            { "kind": "db", "terminal": "T1", "db": { "driver": "{{driver}}", "connection": "{{conn}}", "query": "{{query}}" } }
            """;
        HasError(Validate(Query("sqlserver", "Server=s", "-- x\\n WITH q AS (SELECT 1 AS a) SELECT a FROM q")), "source.db.query", "WITH");
        NoErrors(Validate(Query("sqlserver", "Server=s", "SELECT withdrawn FROM t")));
        NoErrors(Validate(Query("mysql", "host=s", "WITH q AS (SELECT 1 AS a) SELECT a FROM q")));
    }

    [Theory]
    [InlineData("mysql", "host=DB port=3307 password='a b'", "db:3307")]
    [InlineData("mysql", "host=::1", "[::1]:3306")]
    [InlineData("sqlserver", "Server=tcp:sql,1500;Database=x", "sql:1500")]
    [InlineData("sqlserver", "Server=sql\\inst;Port=1600", "sql:1600")]
    [InlineData("sqlserver", "Server=sql;PWD={a;b}}c}", "sql:1433")]
    public void Server_connection_targets_are_read(string driver, string text, string expected)
    {
        Assert.True(DbConnInfo.TryParse(driver, text, out Dictionary<string, string> settings, out string? error), error);
        (string host, int port) = DbConnInfo.Target(driver, settings)!.Value;
        Assert.Equal(expected, $"{host}:{port}");
    }

    [Theory]
    [InlineData("mysql", "host='open")]
    [InlineData("mysql", "host=a host=b")]
    [InlineData("sqlserver", "PWD={open")]
    [InlineData("sqlserver", "PWD=a}b")]
    [InlineData("sqlserver", "Server=a;SERVER=b")]
    public void Bad_server_connection_strings_are_refused(string driver, string text) =>
        Assert.False(DbConnInfo.TryParse(driver, text, out _, out _));

    [Fact]
    public void Proxy_settings_are_checked()
    {
        LoadedConfig<InstanceConfig> bad = Instance(""", "httpsProxy": "http://user:pw@proxy:3128" """);
        HasError(ConfigValidator.ValidateInstance(bad), "runtime.httpsProxy");
        LoadedConfig<InstanceConfig> auth = Instance(""", "httpsProxyAuthorization": "${env:API_TOKEN}" """);
        HasError(ConfigValidator.ValidateInstance(auth), "runtime.httpsProxyAuthorization", "needs runtime.httpsProxy");
        LoadedConfig<InstanceConfig> http = Instance(""", "allowedHttpApiHosts": [ "a.test" ] """);
        HasError(ConfigValidator.ValidateInstance(http), "runtime.allowedHttpApiHosts[0]");
    }

    [Theory]
    [InlineData("example.test", "example.test", 443, true)]
    [InlineData("example.test:8443", "example.test", 443, false)]
    [InlineData("EXAMPLE.test:443", "example.test", 443, true)]
    [InlineData("[::1]:5432", "[::1]", 5432, true)]
    [InlineData("::1", "::1", 5432, false)]
    public void Host_entries_match_host_and_port(string entry, string host, int port, bool matches) =>
        Assert.Equal(matches, HostEntry.AnyMatches([entry], host, port));

    [Theory]
    [InlineData("host=a,b port=5432,6432", "a:5432 b:6432")]
    [InlineData("host=a hostaddr=10.0.0.1", "10.0.0.1:5432")]
    [InlineData("postgresql://u@a:6000,b/db?sslmode=require", "a:6000 b:5432")]
    [InlineData("host='a b' port=1", "a b:1")]
    public void Postgres_connection_targets_are_read(string text, string expected)
    {
        Assert.True(PgConnInfo.TryParse(text, out Dictionary<string, string> settings, out string? error), error);
        Assert.Equal(expected, string.Join(" ", PgConnInfo.Targets(settings).Select(t => $"{t.Host}:{t.Port}")));
    }

    [Fact]
    public void A_source_cannot_use_a_decimal_comma()
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", TestFiles.MinimalWorkflow(
            parse: """{ "decimal": "," }""", extra: $$""", "source": {{Api()}}"""), new LoadOptions { Environment = Env });

        HasError(ConfigValidator.ValidateWorkflow(wf), "parse.decimal", "source");
    }

    private const string PlugSource = """{ "kind": "plug", "terminal": "Dubai", "plug": { "name": "dubai-dld", "settings": { "dataset": "sales" } } }""";

    private List<ConfigIssue> ValidatePlug(string source, string parse = """{ "parser": "csv" }""")
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", TestFiles.MinimalWorkflow(
            parse: parse, extra: $$""", "source": {{source}}"""), new LoadOptions { Environment = Env });
        return [.. wf.Issues, .. ConfigValidator.ValidateWorkflow(wf)];
    }

    [Fact]
    public void A_plug_source_is_checked()
    {
        NoErrors(ValidatePlug(PlugSource));
        HasError(ValidatePlug(PlugSource, """{ "parser": "jsonl" }"""), "parse.parser", "csv");
        HasError(ValidatePlug("""{ "kind": "plug", "terminal": "Dubai" }"""), "source.plug", "required");
        HasError(ValidatePlug(PlugSource.Replace("dubai-dld", "../x")), "source.plug.name");
        HasError(ValidatePlug(PlugSource.Replace("\"plug\", \"terminal\"", "\"db\", \"terminal\"")), "source.plug", "only by kind plug");
    }

    [Fact]
    public void The_instances_plugs_are_checked()
    {
        NoErrors(ConfigValidator.ValidateInstance(Instance(""", "plugs": [ { "name": "a", "path": "/opt/plugs/a", "allowedHosts": [ "x.test" ] } ]""")));
        List<ConfigIssue> bad = [.. ConfigValidator.ValidateInstance(Instance(
            """, "plugs": [ { "name": "a", "path": "plugs/a", "allowedHosts": [] }, { "name": "a", "path": "/b", "allowedHosts": [ "http://x" ], "timeoutSec": 0 } ]"""))];
        HasError(bad, "runtime.plugs[0].path");
        HasError(bad, "runtime.plugs[0].allowedHosts");
        HasError(bad, "runtime.plugs[1].name", "twice");
        HasError(bad, "runtime.plugs[1].allowedHosts[0]");
        HasError(bad, "runtime.plugs[1].timeoutSec");
    }

    [Fact]
    public void In_remote_mode_a_plug_must_be_listed_and_its_secrets_must_come_from_the_environment()
    {
        LoadedConfig<InstanceConfig> instance = Instance(
            """, "allowedEnv": [ "API_TOKEN" ], "plugs": [ { "name": "dubai-dld", "path": "/opt/plugs/dubai-dld", "allowedHosts": [ "x.test" ] } ]""");
        List<ConfigIssue> Check(string source) => [.. WorkflowPolicy.From(instance)!.Check(_files.LoadWorkflow("wf",
            TestFiles.MinimalWorkflow(parse: """{ "parser": "csv" }""", extra: $$""", "source": {{source}}"""), new LoadOptions { Environment = Env }))];
        Assert.DoesNotContain(Check(PlugSource), i => i.Path.StartsWith("source", StringComparison.Ordinal));
        HasError(Check(PlugSource.Replace("dubai-dld", "other")), "source.plug.name", "runtime.plugs");
        HasError(Check(PlugSource.Replace("\"dataset\"", "\"clientKey\"")), "source.plug.settings.clientKey", "${env:NAME}");
        Assert.DoesNotContain(Check(PlugSource.Replace("\"dataset\": \"sales\"", "\"clientKey\": \"${env:API_TOKEN}\"")), i => i.Path.StartsWith("source", StringComparison.Ordinal));
    }
}
