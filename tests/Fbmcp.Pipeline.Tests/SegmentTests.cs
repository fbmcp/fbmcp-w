// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Native;
using Fbmcp.Pipeline.Segments;

namespace Fbmcp.Pipeline.Tests;

/// <summary>Rows for fbmcp-c leave as segments (fbmcp-c docs/segment-format.md), not through fbmdr's JSON.</summary>
public sealed class SegmentTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    [Fact]
    public void An_ingest_rows_reporter_is_routed_to_segments_and_others_stay()
    {
        string config = """
            {"reporters":[{"type":"http","url":"http://127.0.0.1:5080/ingest/rows","auth":{"type":"bearer","token":"${env:SEG_TEST_TOKEN}"}},
                          {"type":"csv","path":"out.csv"}]}
            """;
        Environment.SetEnvironmentVariable("SEG_TEST_TOKEN", "t0k");
        (SegmentTarget? target, string? others) = SegmentRoute.Split(config);
        Assert.Equal("http://127.0.0.1:5080/ingest/segments", target!.Url.ToString());
        Assert.Equal("t0k", target.Token);
        Assert.Equal("csv", (string?)JsonNode.Parse(others!)!["reporters"]![0]!["type"]);
        Assert.Null(SegmentRoute.Split("""{"reporters":[{"type":"http","url":"http://x/ingest/rows"}]}""").Others);
        Assert.Null(SegmentRoute.Split("""{"reporters":[{"type":"csv","path":"a.csv"}]}""").Target);
    }

    [Fact]
    public void A_run_sends_every_matched_row_as_segments()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));

        string zip = _fx.Zip("seg.zip", ("logs/a.log", Fixture.LogLines(2500), false), ("logs/b.log", Fixture.LogLines(30, hour: 11), true));
        RunResult r = _fx.Run(_fx.Workflow(
            parse: $$"""{ "parser": "pattern", "settings": { "pattern": "{{Fixture.Pattern}}" }, "filter": { "attribute": "level", "equals": "ERROR" } }""",
            reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]"""), [zip]);
        listener.Stop();

        Assert.Equal(RunStatus.Succeeded, r.Status);
        long expected = r.Files.Sum(f => (long)f.RecordsMatched);
        Assert.Equal(834 + 10, expected);
        Assert.Equal((ulong)expected, r.Report!.RowsOut);

        long rows = 0, segments = 0;
        var requests = new HashSet<long>();
        lock (bodies)
        {
            foreach (byte[] body in bodies)
            {
                Assert.Equal("FBS1"u8.ToArray(), body[..4]);
                Assert.Equal(SegmentSender.Crc32C(body.AsSpan(0, body.Length - 4)), BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(body.Length - 4)));
                int at = 4;
                int headerLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                JsonObject header = JsonNode.Parse(body.AsSpan(at + 4, headerLen))!.AsObject();
                Assert.True(requests.Add((long)header["request"]!), "a request number is never reused");
                Assert.Equal(r.RunId, (string?)header["run_id"]);
                at += 4 + headerLen;
                int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                at += 4;
                for (int s = 0; s < count; s++)
                {
                    int metaLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    at += 4 + metaLen;
                    int rawLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    int dataLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 4));
                    byte[] columns = new byte[rawLen];
                    Zstd.Decompress(body.AsSpan(at + 8, dataLen), columns);
                    at += 8 + dataLen;
                    // The columns start with the row count (a varint), at most 1,000.
                    int n = columns[0] < 0x80 ? columns[0] : (columns[0] & 0x7F) | (columns[1] << 7);
                    Assert.InRange(n, 1, SegmentEncoder.MaxRows);
                    rows += n;
                    segments++;
                }
                Assert.Equal(body.Length - 4, at);
            }
        }
        Assert.Equal(expected, rows);
        Assert.True(segments >= 2, "a segment never spans two files");
    }

    [Fact]
    public void A_category_value_is_a_row_attribute_in_the_segment()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<byte[]>();
        Task server = Task.Run(() => Serve(listener, bodies));

        string zip = _fx.Zip("cat.zip", ("logs/a.log", Fixture.LogLines(12), false));
        RunResult r = _fx.Run(_fx.Workflow(
            reporters: $$"""[ { "type": "http", "url": "http://127.0.0.1:{{port}}/ingest/rows" } ]""",
            extra: """
                , "categories": { "entries": [ { "name": "severity", "attr": "level" } ] }
                """), [zip]);
        listener.Stop();

        Assert.Equal(RunStatus.Succeeded, r.Status);
        Assert.Equal(12L, r.Categories.Aggregate(0L, (sum, c) => sum + c.Matched));
        bool sawName = false, sawValue = false;
        lock (bodies)
        {
            foreach (byte[] body in bodies)
            {
                int at = 4;
                int headerLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                at += 4 + headerLen;
                int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                at += 4;
                for (int s = 0; s < count; s++)
                {
                    int metaLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    ReadOnlySpan<byte> meta = body.AsSpan(at + 4, metaLen);
                    at += 4 + metaLen;
                    int rawLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
                    int dataLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 4));
                    at += 8 + dataLen;
                    // The category is a column in the metadata, with its value set (the skip index).
                    sawName |= meta.IndexOf("severity"u8) >= 0;
                    sawValue |= meta.IndexOf("ERROR"u8) >= 0;
                }
            }
        }
        Assert.True(sawName, "the category is a row attribute in the segment");
        Assert.True(sawValue, "the derived value is in the attribute's value set");
    }

    /// <summary>A minimal HTTP/1.1 server: reads each request body, answers 204.</summary>
    private static async Task Serve(TcpListener listener, List<byte[]> bodies)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return;
            }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    NetworkStream stream = client.GetStream();
                    while (true)
                    {
                        var head = new StringBuilder();
                        int prev3 = 0;
                        while (true)
                        {
                            int b = stream.ReadByte();
                            if (b < 0) return;
                            head.Append((char)b);
                            prev3 = (prev3 << 8 | b) & 0x7FFFFFFF;
                            if (head.Length >= 4 && head.ToString(head.Length - 4, 4) == "\r\n\r\n") break;
                        }
                        string h = head.ToString();
                        int cl = int.Parse(h.Split("\r\n").First(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))[15..].Trim(),
                            System.Globalization.CultureInfo.InvariantCulture);
                        byte[] body = new byte[cl];
                        await stream.ReadExactlyAsync(body);
                        lock (bodies) bodies.Add(body);
                        await stream.WriteAsync("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
                    }
                }
            });
        }
    }
}
