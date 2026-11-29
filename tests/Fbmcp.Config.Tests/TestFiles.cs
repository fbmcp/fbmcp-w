// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Config.Tests;

/// <summary>A temporary folder with config files, deleted when disposed.</summary>
internal sealed class TestFiles : IDisposable
{
    public TestFiles()
    {
        Root = Path.Combine(Path.GetTempPath(), "fbmcp-config-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(Root, "workflows"));
    }

    public string Root { get; }

    public string Workflows => Path.Combine(Root, "workflows");

    public string Write(string relative, string content)
    {
        string path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public string Workflow(string id, string content) => Write(Path.Combine("workflows", id + ".json"), content);

    public LoadedConfig<WorkflowConfig> LoadWorkflow(string id, string content, LoadOptions? options = null) =>
        ConfigLoader.LoadWorkflow(Workflow(id, content), options);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp files are harmless.
        }
    }

    /// <summary>The repo root (the folder with fbmcp-w.slnx).</summary>
    public static string RepoRoot { get; } = FindRepoRoot();

    public static string Example(string relative) => Path.Combine(RepoRoot, "examples", relative);

    /// <summary>A small valid workflow; tests change one thing at a time.</summary>
    public static string MinimalWorkflow(string id = "wf", string parse = """{ "parser": "lines" }""", string extra = "") => $$"""
        {
          "id": "{{id}}",
          "parse": {{parse}},
          "report": {
            "input": { "fields": [ { "name": "msg", "path": "$.attrs.msg" } ] },
            "reporters": [ { "type": "null" } ]
          }{{extra}}
        }
        """;

    private static string FindRepoRoot()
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
