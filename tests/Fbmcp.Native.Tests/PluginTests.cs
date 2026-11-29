// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Fbmcp.Native.Fbmp;

namespace Fbmcp.Native.Tests;

/// <summary>fbmp's example plugin ("colon": "key: value" lines), built by scripts/build-native.sh.</summary>
public class PluginTests
{
    public static string ColonPlugin => Path.Combine(AppContext.BaseDirectory, "test-plugins", NativeLibraries.FileName("fbmp_colon").Replace("libfbmp_colon", "fbmp_colon", StringComparison.Ordinal));

    // The registry is process-wide, so these tests must not run in parallel with each other.
    private static readonly object Serial = new();

    [Fact]
    public void A_plugin_adds_its_parser_and_it_parses()
    {
        lock (Serial)
        {
            using FbmpPluginRegistry.Use use = FbmpPluginRegistry.Acquire(ColonPlugin);
            Assert.Equal(["colon"], use.ParserNames);
            Assert.True(FbmpSession.ParserExists("colon"));

            using var ctx = new FbmpContext();
            using var session = new FbmpSession(ctx, "colon");
            using FbmpResults r = session.ParseMemory("x", Encoding.UTF8.GetBytes("level: warn\nmsg: hi\n"));
            Assert.Equal(FbmpStatus.Ok, r.Status);
            Assert.NotEqual(0, r.Count);
        }
    }

    [Fact]
    public void A_shared_plugin_stays_until_its_last_user_is_done()
    {
        lock (Serial)
        {
            FbmpPluginRegistry.Use first = FbmpPluginRegistry.Acquire(ColonPlugin);
            FbmpPluginRegistry.Use second = FbmpPluginRegistry.Acquire(ColonPlugin);
            Assert.Equal(1, FbmpPluginRegistry.Count);

            first.Dispose();
            first.Dispose(); // Twice is harmless.
            Assert.True(FbmpSession.ParserExists("colon"));

            second.Dispose();
            Assert.False(FbmpSession.ParserExists("colon"));
            Assert.Equal(0, FbmpPluginRegistry.Count);
        }
    }

    [Fact]
    public void Many_threads_can_share_a_plugin()
    {
        lock (Serial)
        {
            Parallel.For(0, 64, _ =>
            {
                using FbmpPluginRegistry.Use use = FbmpPluginRegistry.Acquire(ColonPlugin);
                Assert.True(FbmpSession.ParserExists("colon"));
            });
            Assert.Equal(0, FbmpPluginRegistry.Count);
            Assert.False(FbmpSession.ParserExists("colon"));
        }
    }

    [Fact]
    public void A_missing_plugin_is_an_error() =>
        Assert.Throws<FbmpException>(() => FbmpPluginRegistry.Acquire(Path.Combine(AppContext.BaseDirectory, "no-such-plugin.dylib")));
}
