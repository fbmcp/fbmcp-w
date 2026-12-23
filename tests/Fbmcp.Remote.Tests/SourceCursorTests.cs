// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Pipeline;

namespace Fbmcp.Remote.Tests;

/// <summary>Source cursors and read leases kept in fbmcp-c (docs/features/sources.md).</summary>
public sealed class SourceCursorTests : IDisposable
{
    private readonly RemoteFixture _fx = new();

    public void Dispose() => _fx.Dispose();

    [Fact]
    public void A_claim_reads_the_cursor_and_a_save_stores_it_and_ends_the_lease()
    {
        using HttpRemoteApi api = _fx.Client();
        var store = new RemoteCursorStore(api);
        using (ISourceClaim claim = store.Claim("wf", "fp", "01AAAAAAAAAAAAAAAAAAAAAAAA"))
        {
            Assert.Null(claim.Cursor);
            Assert.Equal("01AAAAAAAAAAAAAAAAAAAAAAAA", _fx.Api.SourceLeases["wf"]);
            Assert.Null(claim.Save("i:5", 12));
        }
        Assert.Equal("i:5", _fx.Api.SourceCursors["wf"].Cursor);
        Assert.Equal(12, Assert.Single(_fx.Api.SourceSavedRows));
        Assert.False(_fx.Api.SourceLeases.ContainsKey("wf"));
        Assert.DoesNotContain(_fx.Api.Requests, r => r.Method == "DELETE");

        using ISourceClaim next = store.Claim("wf", "fp", "01BBBBBBBBBBBBBBBBBBBBBBBB");
        Assert.Equal("i:5", next.Cursor);
    }

    [Fact]
    public void A_cursor_of_another_fingerprint_is_not_used()
    {
        _fx.Api.SourceCursors["wf"] = new SourceCursorDocument { Fingerprint = "old", Cursor = "i:9" };
        using HttpRemoteApi api = _fx.Client();
        using ISourceClaim claim = new RemoteCursorStore(api).Claim("wf", "new", "01AAAAAAAAAAAAAAAAAAAAAAAA");
        Assert.Null(claim.Cursor);
    }

    [Fact]
    public void A_busy_source_is_refused_before_anything_is_read()
    {
        _fx.Api.SourcesBusy.Add("wf");
        using HttpRemoteApi api = _fx.Client();
        Assert.Throws<SourceBusyException>(() => new RemoteCursorStore(api).Claim("wf", "fp", "01AAAAAAAAAAAAAAAAAAAAAAAA"));
    }

    [Fact]
    public void An_unreachable_api_fails_the_claim_without_a_local_fallback()
    {
        _fx.Api.Down = true;
        using HttpRemoteApi api = _fx.Client();
        Assert.Throws<IOException>(() => new RemoteCursorStore(api).Claim("wf", "fp", "01AAAAAAAAAAAAAAAAAAAAAAAA"));
    }

    [Fact]
    public void A_save_waits_for_the_rows_and_an_unsaved_claim_releases_the_lease()
    {
        using HttpRemoteApi api = _fx.Client();
        var store = new RemoteCursorStore(api);
        _fx.Api.SourceRowsPending = 2;
        using (ISourceClaim claim = store.Claim("wf", "fp", "01AAAAAAAAAAAAAAAAAAAAAAAA"))
        {
            Assert.Null(claim.Save("i:1", 3));
        }
        Assert.Equal("i:1", _fx.Api.SourceCursors["wf"].Cursor);

        using (store.Claim("wf", "fp", "01BBBBBBBBBBBBBBBBBBBBBBBB"))
        {
            // The run failed: no save.
        }
        Assert.False(_fx.Api.SourceLeases.ContainsKey("wf"));
        Assert.Equal("i:1", _fx.Api.SourceCursors["wf"].Cursor);
    }

    [Fact]
    public void A_lost_lease_keeps_the_old_cursor()
    {
        using HttpRemoteApi api = _fx.Client();
        using ISourceClaim claim = new RemoteCursorStore(api).Claim("wf", "fp", "01AAAAAAAAAAAAAAAAAAAAAAAA");
        _fx.Api.SourceLeases["wf"] = "01CCCCCCCCCCCCCCCCCCCCCCCC"; // Another read took it after this lease ended.
        Assert.Contains("lost", claim.Save("i:4", null));
        Assert.False(_fx.Api.SourceCursors.ContainsKey("wf"));
    }
}
