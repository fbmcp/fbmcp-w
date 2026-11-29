// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Model;
using Fbmcp.Config.Store;

namespace Fbmcp.Config.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly TestFiles _files = new();
    private readonly WorkflowStore _store;

    public StoreTests() => _store = new WorkflowStore(_files.Workflows);

    public void Dispose() => _files.Dispose();

    [Fact]
    public void Snapshots_record_only_changes()
    {
        _files.Workflow("wf", TestFiles.MinimalWorkflow());

        WorkflowRevision r1 = _store.Snapshot("wf", RevisionOrigins.Local, "tester");
        WorkflowRevision again = _store.Snapshot("wf", RevisionOrigins.Local, "tester");
        _files.Workflow("wf", TestFiles.MinimalWorkflow(parse: """{ "parser": "jsonl" }"""));
        WorkflowRevision r2 = _store.Snapshot("wf", RevisionOrigins.Local, "tester");

        Assert.Equal(1, r1.Revision);
        AssertSame(r1, again);
        Assert.Equal(2, r2.Revision);
        Assert.NotEqual(r1.Hash, r2.Hash);
        Assert.Equal([1L, 2L], _store.History("wf").Select(r => r.Revision));
        Assert.Equal("jsonl", _store.Get("wf", 2)!.Config["parse"]!["parser"]!.ToString());
        Assert.Equal("tester", _store.Latest("wf")!.Actor);
    }

    /// <summary>The same saved revision (records compare their JsonObject by reference).</summary>
    private void AssertSame(WorkflowRevision expected, WorkflowRevision actual)
    {
        Assert.Equal(expected.Revision, actual.Revision);
        Assert.Equal(expected.Hash, actual.Hash);
        Assert.Equal(expected.SavedAt, actual.SavedAt);
        Assert.Single(System.IO.Directory.EnumerateFiles(Path.Combine(_files.Workflows, "history", "wf")), f => f.EndsWith($"{expected.Revision:D6}.json", StringComparison.Ordinal));
    }

    [Fact]
    public void A_higher_revision_in_the_file_is_kept()
    {
        _files.Workflow("wf", TestFiles.MinimalWorkflow(extra: """, "revision": 40"""));
        Assert.Equal(40, _store.Snapshot("wf", RevisionOrigins.Local, "t").Revision);
    }

    [Fact]
    public void Save_writes_the_file_with_its_revision_and_records_it()
    {
        var config = new WorkflowConfig { Id = "wf", Description = "from remote" };

        WorkflowRevision r1 = _store.Save(config, RevisionOrigins.Remote, "api");
        WorkflowRevision same = _store.Save(config, RevisionOrigins.Remote, "api");
        WorkflowRevision r2 = _store.Save(config with { Description = "changed" }, RevisionOrigins.Remote, "api");

        Assert.Equal(1, r1.Revision);
        AssertSame(r1, same);
        Assert.Equal(2, r2.Revision);
        var loaded = _store.Load("wf");
        Assert.Equal(2, loaded.Config!.Revision);
        Assert.Equal("changed", loaded.Config.Description);
        Assert.Equal(r2.Hash, loaded.Hash);
        Assert.Equal(RevisionOrigins.Remote, r2.Origin);
    }

    [Fact]
    public void List_ignores_the_history_folder_and_other_files()
    {
        _files.Workflow("b", TestFiles.MinimalWorkflow("b"));
        _files.Workflow("a", TestFiles.MinimalWorkflow("a"));
        _files.Write("workflows/notes.txt", "x");
        _store.Snapshot("a", RevisionOrigins.Local, "t");

        Assert.Equal(["a", "b"], _store.ListIds());
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("Upper")]
    [InlineData("")]
    public void Ids_that_are_not_safe_file_names_are_rejected(string id) =>
        Assert.Throws<ArgumentException>(() => _store.PathOf(id));

    [Fact]
    public void Concurrent_writers_get_unique_revisions()
    {
        // Each store stands for another process (run, serve, sync) sharing the folder.
        var stores = Enumerable.Range(0, 4).Select(_ => new WorkflowStore(_files.Workflows)).ToArray();
        Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            stores[i % stores.Length].Save(new WorkflowConfig { Id = "wf", Description = $"change {i}" }, RevisionOrigins.Remote, "t"));

        IReadOnlyList<WorkflowRevision> history = _store.History("wf");
        Assert.Equal(40, history.Count);
        Assert.Equal(Enumerable.Range(1, 40).Select(i => (long)i), history.Select(r => r.Revision));
        Assert.Equal(40, history.Select(r => r.Hash).Distinct().Count());
    }

    [Fact]
    public void A_broken_file_cannot_be_snapshotted()
    {
        _files.Workflow("wf", "{ not json");
        Assert.Throws<InvalidOperationException>(() => _store.Snapshot("wf", RevisionOrigins.Local, "t"));
    }
}
