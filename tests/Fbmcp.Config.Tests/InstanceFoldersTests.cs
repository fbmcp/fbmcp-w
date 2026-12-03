// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Loading;
using Fbmcp.Config.Store;

namespace Fbmcp.Config.Tests;

/// <summary>Two instances never share a folder (docs/features/safety.md).</summary>
public sealed class InstanceFoldersTests : IDisposable
{
    private readonly TestFiles _files = new();

    public void Dispose() => _files.Dispose();

    private LoadedConfig<Model.InstanceConfig> Instance(string id, string work = "./work", string? input = null)
    {
        string inputJson = input is null ? "null" : $"\"{input}\"";
        string file = _files.Write($"{id}.json", $$"""
            { "instanceId": "{{id}}", "audit": { "allowUnsigned": true, "dir": "./audit-{{id}}" },
              "runtime": { "workDir": "{{work}}" }, "backup": { "dir": "./backup-{{id}}" }, "cycle": { "inputDir": {{inputJson}} } }
            """);
        return ConfigLoader.LoadInstance(file, new());
    }

    [Fact]
    public void The_first_instance_claims_its_folders_and_may_claim_them_again()
    {
        Assert.Empty(InstanceFolders.Claim(Instance("a")));
        Assert.Equal("a", File.ReadAllText(Path.Combine(_files.Root, "work", InstanceFolders.MarkerFile)).Trim());
        Assert.True(File.Exists(Path.Combine(_files.Root, "backup-a", InstanceFolders.MarkerFile)));
        Assert.Empty(InstanceFolders.Claim(Instance("a")));
    }

    [Fact]
    public void Another_instance_cannot_use_a_claimed_folder()
    {
        Assert.Empty(InstanceFolders.Claim(Instance("a")));

        IReadOnlyList<string> problems = InstanceFolders.Claim(Instance("b"));

        string problem = Assert.Single(problems);
        Assert.StartsWith("runtime.workDir:", problem, StringComparison.Ordinal);
        Assert.Contains("belongs to instance 'a'", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_input_folder_is_not_created_but_an_existing_one_is_claimed()
    {
        Assert.Empty(InstanceFolders.Claim(Instance("a", input: "./inbox")));
        Assert.False(Directory.Exists(Path.Combine(_files.Root, "inbox")));

        Directory.CreateDirectory(Path.Combine(_files.Root, "inbox"));
        Assert.Empty(InstanceFolders.Claim(Instance("a", input: "./inbox")));
        Assert.Contains("cycle.inputDir", Assert.Single(InstanceFolders.Claim(Instance("b", work: "./work-b", input: "./inbox"))), StringComparison.Ordinal);
    }
}
