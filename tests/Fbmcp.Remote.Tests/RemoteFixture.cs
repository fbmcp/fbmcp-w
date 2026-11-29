// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Audit;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Store;
using Fbmcp.Config.Validation;
using Fbmcp.Native;

namespace Fbmcp.Remote.Tests;

/// <summary>An instance folder in remote mode, wired to a <see cref="FakeApi"/>.</summary>
internal sealed class RemoteFixture : IDisposable
{
    public const string Key = "remote-tests-key-0123456789abcdef";

    public RemoteFixture(string workflows = "\"wf\"")
    {
        NativeLibraries.Initialize();
        Root = Path.Combine(Path.GetTempPath(), "fbmcp-remote-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(Root, "workflows"));
        Directory.CreateDirectory(Inputs);
        File.WriteAllText(ConfigFile, $$"""
            {
              "instanceId": "agent-1",
              "runtime": { "maxConcurrentRuns": 2, "allowedInputRoots": [ "./in" ] },
              "audit": { "hmacKey": "${env:FBMCP_AUDIT_KEY}" },
              "remote": { "enabled": true, "baseUrl": "https://api.example.test", "auth": { "token": "${env:FBMCP_API_TOKEN}" }, "workflows": [ {{workflows}} ] }
            }
            """);
        Env = new Dictionary<string, string> { ["FBMCP_AUDIT_KEY"] = Key, ["FBMCP_API_TOKEN"] = FakeApi.Token };
    }

    public string Root { get; }
    public string ConfigFile => Path.Combine(Root, "fbmcp.json");
    public string Inputs => Path.Combine(Root, "in");
    public string AuditDir => Path.Combine(Root, "audit");
    public Dictionary<string, string> Env { get; }
    public FakeApi Api { get; } = new();

    public LoadedConfig<InstanceConfig> Instance()
    {
        var loaded = ConfigLoader.LoadInstance(ConfigFile, new LoadOptions { Environment = Env });
        Assert.False(loaded.HasErrors, string.Join("; ", loaded.Issues));
        Assert.DoesNotContain(ConfigValidator.ValidateInstance(loaded), i => i.Severity == IssueSeverity.Error);
        return loaded;
    }

    public WorkflowStore Store() => new(Path.Combine(Root, "workflows"));

    public AuditTrail Trail() => new(AuditDir, Encoding.UTF8.GetBytes(Key), "tester", "host");

    public HttpRemoteApi Client(RemoteAuthType type = RemoteAuthType.Bearer, string token = FakeApi.Token) =>
        new(new Uri("https://api.example.test"), new RemoteAuthConfig { Type = type, Token = token }, Api,
            new RetryPolicy { MaxAttempts = 3, FirstDelay = TimeSpan.FromMilliseconds(5), MaxDelay = TimeSpan.FromMilliseconds(20) });

    public ConfigSync Sync(HttpRemoteApi client, WorkflowStore? store = null, Dictionary<string, string>? env = null) =>
        new(store ?? Store(), client, Trail(), "agent-1", "tester", env ?? Env, wf => NativeValidator.ValidateWorkflow(wf));

    public string WorkflowFile(string id = "wf") => Path.Combine(Root, "workflows", id + ".json");

    /// <summary>A valid workflow as JSON. <paramref name="parser"/> varies it.</summary>
    public static JsonObject Workflow(string id = "wf", string parser = "lines", string description = "test") =>
        JsonNode.Parse($$"""
            {
              "id": "{{id}}",
              "description": "{{description}}",
              "extract": { "match": { "extensions": [".log"], "recursive": true } },
              "parse": { "parser": "{{parser}}" },
              "report": {
                "input": { "fields": [ { "name": "file", "path": "$.source.path" }, { "name": "msg", "path": "$.attrs.msg" } ] },
                "reporters": [ { "type": "csv", "path": "out/report.csv" } ]
              }
            }
            """)!.AsObject();

    public void WriteLocal(JsonObject workflow, string id = "wf") =>
        File.WriteAllText(WorkflowFile(id), workflow.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

    /// <summary>A ZIP in the allowed input folder with <paramref name="files"/> logs of 3 lines each.</summary>
    public string Zip(string name = "in.zip", int files = 1)
    {
        string path = Path.Combine(Inputs, name);
        if (File.Exists(path)) return path;
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (int i = 0; i < files; i++)
        {
            using var w = new StreamWriter(zip.CreateEntry($"logs/{i:D3}.log").Open());
            w.Write("one\ntwo\nthree\n");
        }
        return path;
    }

    public List<string> AuditTypes() =>
        Directory.GetFiles(AuditDir, "????-??-??.ndjson").Order(StringComparer.Ordinal)
            .SelectMany(File.ReadAllLines).Select(l => JsonNode.Parse(l)!["type"]!.GetValue<string>()).ToList();

    public void AssertAuditVerifies()
    {
        AuditVerification v = AuditVerifier.Verify(AuditDir, Encoding.UTF8.GetBytes(Key));
        Assert.True(v.Ok, v.Problem?.ToString());
    }

    public void Dispose()
    {
        Api.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp files are harmless.
        }
    }
}
