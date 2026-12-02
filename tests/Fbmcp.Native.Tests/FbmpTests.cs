// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Fbmcp.Native.Fbme;
using Fbmcp.Native.Fbmp;

namespace Fbmcp.Native.Tests;

public sealed class FbmpTests : IDisposable
{
    private const string Log =
        "2026-11-29T10:00:00Z [INFO] main app: started\n" +
        "2026-11-29T10:00:01Z [WARN] io db: timeout after 5s\n" +
        "2026-11-29T10:00:02Z [ERROR] io db: connection timeout\n" +
        "2026-11-29T10:00:03Z [ERROR] main app: disk full\n";

    private const string Pattern = "%{ts:iso8601} [%{level}] %{thread} %{logger}: %{msg}";

    private readonly FbmpContext _ctx = new(new FbmpContextOptions { Threads = 2 });

    public void Dispose() => _ctx.Dispose();

    private FbmpSession PatternSession(FbmpFilter? filter = null) =>
        new(_ctx, "pattern", new Dictionary<string, string> { ["pattern"] = Pattern }, filter);

    [Fact]
    public void Context_reports_its_resolved_settings()
    {
        Assert.Equal(2, _ctx.Threads);
        Assert.True(_ctx.MemoryBudget > 0);
        Assert.InRange(_ctx.MaxCpuPercent, 1, 100);
    }

    [Fact]
    public void Built_in_parsers_exist()
    {
        foreach (string name in new[] { "lines", "pattern", "jsonl", "syslog", "logfmt", "csv" })
        {
            Assert.True(FbmpSession.ParserExists(name), name);
        }
        Assert.False(FbmpSession.ParserExists("no-such-parser"));
    }

    [Fact]
    public void An_unknown_parser_is_an_error()
    {
        var ex = Assert.Throws<FbmpException>(() => new FbmpSession(_ctx, "no-such-parser"));
        Assert.NotEqual(FbmpStatus.Ok, ex.Status);
    }

    [Fact]
    public void Pattern_parser_with_a_combined_filter()
    {
        using var warn = FbmpFilter.Attribute("level", FbmpTextOp.Equals, "WARN");
        using var error = FbmpFilter.Attribute("level", FbmpTextOp.Equals, "ERROR");
        using var level = FbmpFilter.Or(warn, error);
        using var timeout = FbmpFilter.Text(FbmpTextOp.Contains, "TIMEOUT", caseInsensitive: true);
        using var filter = FbmpFilter.And(level, timeout);
        using FbmpSession session = PatternSession(filter);

        using FbmpResults r = session.ParseMemory("app.log", Encoding.UTF8.GetBytes(Log));

        Assert.Equal(FbmpStatus.Ok, r.Status);
        Assert.Equal(["WARN", "ERROR"], r.Select(rec => rec.GetString("level")));
        FbmpRecord first = r[0];
        Assert.True(first.HasTime);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 10, 0, 1, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000, first.TimestampNs);
        Assert.Equal("timeout after 5s", first.GetString("msg"));
        Assert.Equal("db", first.GetString("logger"));
        Assert.Equal(2UL, first.LineNumber);
        Assert.Equal("", first.GetString("not-a-key"));

        // fbmp's prefilter skips records that cannot match, so Seen counts only the records
        // it parsed, not every line.
        FbmpInputStats input = Assert.Single(r.Inputs);
        Assert.Equal(2UL, input.Matched);
        Assert.InRange(input.Seen, 2UL, 4UL);
        Assert.Equal((ulong)Encoding.UTF8.GetByteCount(Log), input.Bytes);
    }

    [Fact]
    public void Attributes_come_in_template_order()
    {
        using FbmpSession session = PatternSession();
        using FbmpResults r = session.ParseMemory("app.log", Encoding.UTF8.GetBytes(Log));

        FbmpRecord rec = r[0];
        var keys = Enumerable.Range(0, rec.AttributeCount).Select(i => rec.GetAttribute(i).KeyString).ToList();
        Assert.Equal(["level", "thread", "logger", "msg"], keys);
    }

    [Fact]
    public void Stream_copies_each_piece()
    {
        using FbmpSession session = PatternSession();
        byte[] all = Encoding.UTF8.GetBytes(Log);
        var buffer = new byte[16];

        using FbmpStream stream = session.OpenStream("app.log");
        for (int at = 0; at < all.Length; at += buffer.Length)
        {
            int n = Math.Min(buffer.Length, all.Length - at);
            all.AsSpan(at, n).CopyTo(buffer);
            FbmpAction action = stream.Feed(buffer.AsSpan(0, n), (ulong)at, last: at + n == all.Length);
            Assert.Equal(FbmpAction.Continue, action);
            Array.Fill(buffer, (byte)'#'); // The stream must not keep pointers into our buffer.
        }
        using FbmpResults r = stream.Finish();

        Assert.Equal(FbmpStatus.Ok, r.Status);
        Assert.Equal(["started", "timeout after 5s", "connection timeout", "disk full"], r.Select(rec => rec.GetString("msg")));
    }

    [Fact]
    public void Disposing_a_stream_without_finishing_aborts_it()
    {
        using FbmpSession session = PatternSession();
        FbmpStream stream = session.OpenStream("x.log");
        stream.Feed("2026-11-29T10:00:00Z [INFO] a b: c\n"u8, 0);
        stream.Dispose();

        Assert.Throws<ObjectDisposedException>(() => stream.Finish());
    }

    [Fact]
    public void Records_cannot_be_read_after_their_results_are_disposed()
    {
        using FbmpSession session = PatternSession();
        FbmpResults r = session.ParseMemory("app.log", Encoding.UTF8.GetBytes(Log));
        FbmpRecord rec = r[0];
        r.Dispose();

        Assert.Throws<ObjectDisposedException>(() => rec.RawString);
    }

    [Fact]
    public void Jsonl_parser_reads_the_time_key()
    {
        using var session = new FbmpSession(_ctx, "jsonl");
        byte[] data = """
            {"ts":"2026-11-29T10:00:00Z","level":"info","msg":"hello","n":3}
            {"ts":"2026-11-29T10:00:01Z","level":"warn","msg":"bye"}

            """u8.ToArray();

        using FbmpResults r = session.ParseMemory("x.jsonl", data);

        Assert.Equal(2, r.Count);
        Assert.True(r[0].HasTime);
        Assert.Equal("hello", r[0].GetString("msg"));
        Assert.Equal("3", r[0].GetString("n"));
        Assert.Equal("", r[0].GetString("ts"));
    }

    [Fact]
    public void ParseFiles_numbers_inputs_in_list_order()
    {
        using TempDir dir = TestPaths.NewTempDir();
        string a = Path.Combine(dir.Path, "a.log");
        string b = Path.Combine(dir.Path, "b.log");
        File.WriteAllText(a, "one\ntwo\n");
        File.WriteAllText(b, "three\n");
        using var session = new FbmpSession(_ctx, "lines");

        using FbmpResults r = session.ParseFiles([a, b]);

        Assert.Equal([0u, 0u, 1u], r.Select(rec => rec.InputIndex));
        Assert.Equal(["one", "two", "three"], r.Select(rec => rec.GetString("msg")));
        Assert.Equal(2, r.Inputs.Count);
    }

    [Fact]
    public void Ranges_from_fbme_locations_parse_in_place()
    {
        // fbme finds where NET.INF's bytes are; fbmp reads them from the archive without copying.
        string archive = TestPaths.Zip("python_stored.zip");
        using var fbme = new FbmeContext();
        using FbmeManifest m = fbme.Extract(new FbmeRequest
        {
            Archives = [archive],
            Folder = "drivers/x64",
            Extensions = [".inf"],
        });
        FbmeFileRecord inf = Assert.Single(m.Files);
        Assert.True(inf.DirectlyReadable);

        using var filter = FbmpFilter.Text(FbmpTextOp.Prefix, "Signature=");
        using var session = new FbmpSession(_ctx, "lines", filter: filter);
        using FbmpResults r = session.ParseRanges(archive, inf.Ranges.Select(x => (x.Offset, x.Length)).ToList());

        Assert.Equal(FbmpStatus.Ok, r.Status);
        Assert.Equal(20, r.Count);
        Assert.All(r, rec => Assert.Equal("Signature=$Windows NT$", rec.GetString("msg")));
        Assert.Equal(20UL, r.Inputs[0].Matched);
        Assert.Equal(inf.UncompressedSize, r.Inputs[0].Bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetBatch_matches_record_by_record_api(bool copyStrings)
    {
        using var session = new FbmpSession(
            _ctx, "pattern",
            new Dictionary<string, string> { ["pattern"] = Pattern },
            options: new FbmpSessionOptions { CopyStrings = copyStrings });
        using FbmpResults r = session.ParseMemory("app.log", Encoding.UTF8.GetBytes(Log));

        Assert.Equal(FbmpStatus.Ok, r.Status);
        Assert.True(r.BatchCount >= 1);

        int globalIdx = 0;
        for (int b = 0; b < r.BatchCount; b++)
        {
            FbmpBatchView batch = r.GetBatch(b);
            Assert.Equal(0u, batch.InputIndex);
            for (int i = 0; i < batch.Count; i++)
            {
                FbmpRecord rec = r[globalIdx++];
                Assert.Equal(rec.TimestampNs, batch.TimestampNs(i));
                Assert.Equal(rec.TimeFlags, batch.TimeFlags(i));
                Assert.Equal(rec.HasTime, batch.HasTime(i));
                Assert.Equal(rec.Flags, batch.Flags(i));
                Assert.Equal(rec.ByteOffset, batch.ByteOffset(i));
                Assert.Equal(rec.LineNumber, batch.LineNumber(i));
                Assert.Equal(rec.RawString, Encoding.UTF8.GetString(batch.Raw(i)));
                Assert.Equal(rec.AttributeCount, batch.AttrCount(i));

                int attrBegin = batch.AttrBegin(i);
                for (int a = 0; a < rec.AttributeCount; a++)
                {
                    FbmpKeyValue kv = rec.GetAttribute(a);
                    Assert.Equal(kv.KeyString, Encoding.UTF8.GetString(batch.AttrKey(attrBegin + a)));
                    Assert.Equal(kv.ValueString, Encoding.UTF8.GetString(batch.AttrValue(attrBegin + a)));
                }
            }
        }
        Assert.Equal(r.Count, globalIdx);
        Assert.Throws<ArgumentOutOfRangeException>(() => r.GetBatch(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => r.GetBatch(r.BatchCount));
    }

    [Fact]
    public void ParseInputs_handles_mixed_file_ranges_and_compressed()
    {
        using TempDir dir = TestPaths.NewTempDir();
        string plainFile = Path.Combine(dir.Path, "plain.log");
        File.WriteAllText(plainFile, "Signature=plain-one\nSignature=plain-two\n");

        string archive = TestPaths.Zip("python_stored.zip");
        using var fbme = new FbmeContext();
        using FbmeManifest m = fbme.Extract(new FbmeRequest
        {
            Archives = [archive],
            Folder = "drivers/x64",
            Extensions = [".inf"],
        });
        FbmeFileRecord inf = Assert.Single(m.Files);

        var inputs = new List<FbmpInputDesc>
        {
            FbmpInputDesc.File(plainFile, sourceId: 10),
            FbmpInputDesc.FromRanges(archive, inf.Ranges.Select(x => (x.Offset, x.Length)).ToList(), sourceId: 20),
            FbmpInputDesc.Compressed(
                archive, inf.Ranges[0].Offset, inf.Ranges[0].Length,
                FbmpCodec.Stored, inf.UncompressedSize, inf.Crc32, sourceId: 30),
        };

        using var filter = FbmpFilter.Text(FbmpTextOp.Prefix, "Signature=");
        using var session = new FbmpSession(_ctx, "lines", filter: filter);
        using FbmpResults r = session.ParseInputs(inputs);

        Assert.Equal(FbmpStatus.Ok, r.Status);
        Assert.Equal(3, r.Inputs.Count);
        Assert.Equal(2UL, r.Inputs[0].Matched);
        Assert.Equal(20UL, r.Inputs[1].Matched);
        Assert.Equal(20UL, r.Inputs[2].Matched);
        Assert.Equal(42, r.Count);

        var countsByInput = new int[3];
        for (int b = 0; b < r.BatchCount; b++)
        {
            FbmpBatchView batch = r.GetBatch(b);
            countsByInput[batch.InputIndex] += batch.Count;
        }
        Assert.Equal([2, 20, 20], countsByInput);
    }

    [Fact]
    public void ParseInputs_empty_list_returns_empty_results()
    {
        using var session = new FbmpSession(_ctx, "lines");
        using FbmpResults r = session.ParseInputs([]);

        Assert.Equal(FbmpStatus.Ok, r.Status);
        Assert.Equal(0, r.Count);
        Assert.Equal(0, r.BatchCount);
        Assert.Empty(r.Inputs);
    }
}
