// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Validation;

namespace Fbmcp.Config.Tests;

/// <summary>What a workflow pulled from the API may do on an instance in remote mode.</summary>
public sealed class WorkflowPolicyTests : IDisposable
{
    private readonly TestFiles _files = new();

    private static readonly Dictionary<string, string> Env = new()
    {
        ["FBMCP_API_TOKEN"] = "token",
        ["FBMCP_AUDIT_KEY"] = "audit-key-0123456789abcdef0123456789",
        ["KEYCLOAK_ADMIN_PASSWORD"] = "secret",
        ["REPORT_TOKEN"] = "report",
        ["OTHER"] = "other",
    };

    public void Dispose() => _files.Dispose();

    private WorkflowPolicy? Policy(bool remote = true, string runtime = "")
    {
        string path = _files.Write("fbmcp.json", $$"""
            {
              "instanceId": "agent-1",
              "runtime": { "allowedInputRoots": [ "./in" ] {{runtime}} },
              "audit": { "hmacKey": "${env:FBMCP_AUDIT_KEY}" },
              "remote": { "enabled": {{(remote ? "true" : "false")}}, "baseUrl": "https://api.example.test",
                          "auth": { "token": "${env:FBMCP_API_TOKEN}" }, "workflows": [ "wf" ] }
            }
            """);
        LoadedConfig<InstanceConfig> instance = ConfigLoader.LoadInstance(path, new LoadOptions { Environment = Env });
        Assert.False(instance.HasErrors, string.Join("; ", instance.Issues));
        return WorkflowPolicy.From(instance);
    }

    private IReadOnlyList<ConfigIssue> Check(WorkflowPolicy policy, string parse = "", string reporter = """{ "type": "csv", "path": "-" }""",
        string report = "")
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", $$"""
            {
              "id": "wf",
              "parse": { "parser": "lines" {{parse}} },
              "report": { "attributes": [ "msg" ], "reporters": [ {{reporter}} ] {{report}} }
            }
            """, new LoadOptions { Environment = Env });
        Assert.NotNull(wf.Config);
        return policy.Check(wf);
    }

    private static void AssertOnlyError(IReadOnlyList<ConfigIssue> issues, string path, string text)
    {
        ConfigIssue issue = Assert.Single(issues);
        Assert.Equal(IssueSeverity.Error, issue.Severity);
        Assert.Equal(path, issue.Path);
        Assert.Contains(text, issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Local_instances_have_no_policy() => Assert.Null(Policy(remote: false));

    [Fact]
    public void A_plain_workflow_passes() => Assert.Empty(Check(Policy()!));

    [Fact]
    public void Plugins_must_be_listed()
    {
        string plugin = _files.Write("plugins/libp.so", "");
        AssertOnlyError(Check(Policy()!, parse: """, "plugins": [ "../plugins/libp.so" ]"""),
            "parse.plugins[0]", "runtime.allowedPlugins");
        AssertOnlyError(Check(Policy()!, reporter: """{ "type": "x", "plugin": "/tmp/evil.so" }"""),
            "report.reporters[0].plugin", "runtime.allowedPlugins");
        AssertOnlyError(Check(Policy()!, report: """, "runtime": { "plugin_dirs": [ "/tmp" ] }"""),
            "report.runtime.plugin_dirs[0]", "runtime.allowedPlugins");

        Assert.Empty(Check(Policy(runtime: """, "allowedPlugins": [ "./plugins/libp.so" ]""")!,
            parse: """, "plugins": [ "../plugins/libp.so" ]"""));
        Assert.True(File.Exists(plugin));
    }

    [Fact]
    public void Environment_variables_must_be_listed_and_secrets_never_are()
    {
        WorkflowPolicy policy = Policy(runtime: """, "allowedEnv": [ "REPORT_TOKEN", "FBMCP_API_TOKEN", "KEYCLOAK_ADMIN_PASSWORD" ]""")!;
        string Header(string name) =>
            $$"""{ "type": "http", "url": "https://api.example.test/in", "headers": { "Authorization": "Bearer ${env:{{name}}}" } }""";

        Assert.Empty(Check(policy, reporter: Header("REPORT_TOKEN")));
        AssertOnlyError(Check(policy, reporter: Header("OTHER")), "report.reporters[0].headers.Authorization", "OTHER");
        AssertOnlyError(Check(policy, reporter: Header("FBMCP_API_TOKEN")), "report.reporters[0].headers.Authorization", "FBMCP_API_TOKEN");
        AssertOnlyError(Check(policy, reporter: Header("KEYCLOAK_ADMIN_PASSWORD")), "report.reporters[0].headers.Authorization", "KEYCLOAK");
    }

    [Fact]
    public void The_instance_secret_variables_are_never_readable_whatever_their_name()
    {
        string path = _files.Write("fbmcp.json", """
            {
              "instanceId": "agent-1",
              "runtime": { "allowedInputRoots": [ "./in" ], "allowedEnv": [ "OTHER" ] },
              "audit": { "hmacKey": "${env:FBMCP_AUDIT_KEY}" },
              "remote": { "enabled": true, "baseUrl": "https://api.example.test", "auth": { "token": "${env:OTHER}" }, "workflows": [ "wf" ] }
            }
            """);
        WorkflowPolicy policy = WorkflowPolicy.From(ConfigLoader.LoadInstance(path, new LoadOptions { Environment = Env }))!;
        AssertOnlyError(Check(policy, reporter: """{ "type": "csv", "path": "-", "name": "${env:OTHER}" }"""), "report.reporters[0].name", "OTHER");
    }

    [Fact]
    public void Reporter_files_must_be_under_the_work_dir_or_an_output_root()
    {
        WorkflowPolicy policy = Policy(runtime: """, "allowedOutputRoots": [ "./out" ]""")!;
        Assert.Empty(Check(policy, reporter: """{ "type": "csv", "path": "../out/r.csv" }"""));
        Assert.Empty(Check(policy, reporter: """{ "type": "csv", "path": "../work/r.csv" }"""));
        AssertOnlyError(Check(policy, reporter: """{ "type": "csv", "path": "../out/../etc/r.csv" }"""), "report.reporters[0].path", "allowedOutputRoots");
        AssertOnlyError(Check(policy, reporter: """{ "type": "csv", "path": "../outside/r.csv" }"""), "report.reporters[0].path", "allowedOutputRoots");
        AssertOnlyError(Check(policy, reporter: """{ "type": "http", "url": "https://api.example.test", "dead_letter_path": "/etc/cron.d/x" }"""),
            "report.reporters[0].dead_letter_path", "allowedOutputRoots");
    }

    [Fact]
    public void A_link_inside_an_output_root_cannot_lead_out_of_it()
    {
        Directory.CreateDirectory(Path.Combine(_files.Root, "out"));
        Directory.CreateDirectory(Path.Combine(_files.Root, "outside"));
        Directory.CreateSymbolicLink(Path.Combine(_files.Root, "out", "escape"), Path.Combine(_files.Root, "outside"));
        WorkflowPolicy policy = Policy(runtime: """, "allowedOutputRoots": [ "./out" ]""")!;
        AssertOnlyError(Check(policy, reporter: """{ "type": "csv", "path": "../out/escape/r.csv" }"""), "report.reporters[0].path", "allowedOutputRoots");
    }

    [Fact]
    public void Reporters_send_only_to_listed_hosts_over_tls()
    {
        WorkflowPolicy policy = Policy(runtime: """, "allowedReportHosts": [ "siem.example.test" ]""")!;
        Assert.Empty(Check(policy, reporter: """{ "type": "http", "url": "https://siem.example.test/in" }"""));
        Assert.Empty(Check(policy, reporter: """{ "type": "http", "url": "https://API.example.test/in" }"""));
        AssertOnlyError(Check(policy, reporter: """{ "type": "http", "url": "https://evil.example.test/in" }"""),
            "report.reporters[0].url", "allowedReportHosts");
        AssertOnlyError(Check(policy, reporter: """{ "type": "http", "url": "http://siem.example.test/in" }"""),
            "report.reporters[0].url", "https");
        AssertOnlyError(Check(policy, reporter: """{ "type": "http", "url": "file:///etc/passwd" }"""),
            "report.reporters[0].url", "https");
        AssertOnlyError(Check(policy, reporter: """{ "type": "http", "url": "https://siem.example.test", "verify_tls": false }"""),
            "report.reporters[0].verify_tls", "TLS");
        AssertOnlyError(Check(policy, reporter: """{ "type": "http", "url": "https://siem.example.test", "proxy": "http://evil.example.test:8080" }"""),
            "report.reporters[0].proxy", "https");
    }

    [Fact]
    public void Summary_category_and_rule_reporters_are_checked_too()
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", """
            {
              "id": "wf",
              "report": { "attributes": [ "msg" ], "reporters": [ { "type": "csv", "path": "-" } ] },
              "summary": { "reporters": [ { "type": "http", "url": "https://evil.example.test" } ] },
              "categories": { "reporters": [ { "type": "csv", "path": "/etc/x.csv" } ] }
            }
            """, new LoadOptions { Environment = Env });
        IReadOnlyList<ConfigIssue> issues = Policy()!.Check(wf);
        Assert.Equal(["categories.reporters[0].path", "summary.reporters[0].url"], issues.Select(i => i.Path).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_policy_runs_before_the_native_check()
    {
        LoadedConfig<WorkflowConfig> wf = _files.LoadWorkflow("wf", """
            { "id": "wf", "parse": { "parser": "lines", "plugins": [ "/tmp/evil.so" ] }, "report": { "attributes": [ "msg" ], "reporters": [ { "type": "csv", "path": "-" } ] } }
            """, new LoadOptions { Environment = Env });
        bool nativeRan = false;
        List<ConfigIssue> issues = ConfigValidator.ValidateWorkflow(wf, Policy(), _ => { nativeRan = true; return []; });
        Assert.False(nativeRan);
        Assert.Contains(issues, i => i.Path == "parse.plugins[0]");
    }
}
