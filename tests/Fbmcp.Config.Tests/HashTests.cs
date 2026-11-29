// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Config.Tests;

public sealed class HashTests : IDisposable
{
    private readonly TestFiles _files = new();

    public void Dispose() => _files.Dispose();

    private string? Hash(string json) => _files.LoadWorkflow("wf", json).Hash;

    [Fact]
    public void Formatting_key_order_and_comments_do_not_change_the_hash()
    {
        string a = Hash("""{ "id": "wf", "extract": { "kind": "cab", "folder": "logs" } }""")!;
        string b = Hash("""
            // same meaning
            {
              "extract": { "folder": "logs", "kind": "cab" },
              "id": "wf",
            }
            """)!;

        Assert.Equal(a, b);
        Assert.Matches("^[0-9a-f]{64}$", a);
    }

    [Fact]
    public void Writing_a_default_explicitly_does_not_change_the_hash()
    {
        Assert.Equal(
            Hash("""{ "id": "wf" }"""),
            Hash("""{ "id": "wf", "extract": { "kind": "zip", "match": { "recursive": false } }, "parse": { "options": { "lineNumbers": true } } }"""));
    }

    [Fact]
    public void Revision_and_schema_link_do_not_change_the_hash()
    {
        Assert.Equal(
            Hash("""{ "id": "wf", "revision": 1 }"""),
            Hash("""{ "id": "wf", "revision": 9, "$schema": "x.json" }"""));
    }

    [Fact]
    public void A_changed_value_changes_the_hash()
    {
        Assert.NotEqual(Hash("""{ "id": "wf" }"""), Hash("""{ "id": "wf", "extract": { "kind": "cab" } }"""));
    }

    [Fact]
    public void The_value_behind_an_env_reference_does_not_change_the_hash()
    {
        string json = """{ "id": "wf", "report": { "reporters": [ { "type": "http", "url": "${env:URL}" } ] } }""";
        string path = _files.Workflow("wf", json);

        var one = Loading.ConfigLoader.LoadWorkflow(path, new() { Environment = new Dictionary<string, string> { ["URL"] = "https://a" } });
        var two = Loading.ConfigLoader.LoadWorkflow(path, new() { Environment = new Dictionary<string, string> { ["URL"] = "https://b" } });

        Assert.Equal(one.Hash, two.Hash);
        Assert.NotEqual(
            one.Resolved!.Report["reporters"]![0]!["url"]!.ToString(),
            two.Resolved!.Report["reporters"]![0]!["url"]!.ToString());
    }
}
