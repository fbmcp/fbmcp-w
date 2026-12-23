// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Fbmcp.Config.Model;
using Fbmp;

namespace Fbmcp.Pipeline.Tests;

/// <summary>
/// The exact bytes of the NDJSON lines the bridge hands to fbmdr, for awkward text and times. fbmdr reads the lines
/// back, so a change in escaping would not show in its rows; these tests compare the bytes themselves with files saved
/// from an earlier build (Golden/). Set FBMCP_WRITE_GOLDEN=1 to write the files again after a deliberate change.
/// </summary>
public sealed class NdjsonBytesTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private static readonly string[] PatternLines =
    [
        "2026-11-29T10:00:01.123Z [WARN] io db: timeout with \"quotes\" and back\\slash",
        "1969-07-20T20:17:40.999Z [INFO] t1 moon: one small step é ñ 日本 😀",
        "2026-02-03T04:05:06Z [ERR<>&'] t2 x: tab\there ctrl\u0001 sep\u2028 del\u007f",
        "2026-01-01T00:00:00.5Z [INFO] t3 y: bad \uFFFF end",
        "no time here",
        "1900-01-01T00:00:00.001Z [INFO] t4 z: old <script>alert('x')</script> + = ~",
        "2026-12-31T23:59:59.999999999Z [DEBUG] t5 nanos: last moment",
    ];

    private static readonly string[] LogfmtLines =
    [
        "k=1 k=2 other=x",
        "k=\"a \\\"q\\\"\" k=é other=\"😀\"",
        "a=1 b=2 c=3 a=4 a=5",
        "zeta=1 alpha=2 Mid=3 _u=4 Ä=5",
        "e= f=\"\" g=\"<&>\"",
        "msg=\"tab\\there\" bad=BAD",
    ];

    /// <summary>The lines as UTF-8, each <paramref name="times"/> times; "BAD" and U+FFFF become invalid UTF-8 bytes.</summary>
    private string Input(string name, string[] lines, int times)
    {
        var bytes = new List<byte>();
        for (int t = 0; t < times; t++)
        {
            foreach (string line in lines)
            {
                byte[] b = Encoding.UTF8.GetBytes(line);
                for (int i = 0; i < b.Length; i++)
                {
                    if (i + 2 < b.Length && b[i] == 0xEF && b[i + 1] == 0xBF && b[i + 2] == 0xBF)
                    {
                        bytes.AddRange([0xFF, 0xFE]);
                        i += 2;
                    }
                    else if (i + 2 < b.Length && b[i] == 'B' && b[i + 1] == 'A' && b[i + 2] == 'D')
                    {
                        bytes.AddRange([0xC3, 0x28, 0xE2]);
                        i += 2;
                    }
                    else
                    {
                        bytes.Add(b[i]);
                    }
                }
                bytes.Add((byte)'\n');
            }
        }
        string path = _fx.Input(name);
        File.WriteAllBytes(path, [.. bytes]);
        return path;
    }

    private static byte[] Write(string path, string parser, Dictionary<string, string>? settings, DuplicateAttributes duplicates)
    {
        FbmpContext context = SharedContexts.ForFbmp(new FbmpContextOptions());
        using var session = new FbmpSession(context, parser, settings);
        using FbmpResults results = session.ParseFile(path, 1);
        RecordBatchView[] batches = RecordBatchView.All(results);
        var row = new RowContext { Instance = "i", Workflow = "wf", ConfigHash = "h", RunId = "r", Revision = 3 };
        using var writer = new NdjsonRecordWriter(new BridgeConfig { DuplicateAttributes = duplicates }, row);
        var output = new ArrayBufferWriter<byte>();
        long written = writer.Write(results, batches, new FileSource("a.zip", "", "logs/a.log", "t1"), output, () => true);
        Assert.True(written > 0);
        return output.WrittenSpan.ToArray();
    }

    private static void Same(string name, byte[] actual, bool whole)
    {
        string fileName = name + (whole ? ".ndjson" : ".sha256");
        byte[] expected = whole ? actual : Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(actual)));
        if (Environment.GetEnvironmentVariable("FBMCP_WRITE_GOLDEN") == "1")
        {
            // Into the source folder, next to this file; the build copies them to the output folder.
            string source = Path.Combine(SourceFolder(), "Golden");
            Directory.CreateDirectory(source);
            File.WriteAllBytes(Path.Combine(source, fileName), expected);
            return;
        }
        string file = Path.Combine(AppContext.BaseDirectory, "Golden", fileName);
        Assert.True(File.Exists(file), $"{file} is missing");
        byte[] saved = File.ReadAllBytes(file);
        if (whole)
        {
            // Line by line first, so a failure names the line.
            string[] want = Encoding.UTF8.GetString(saved).Split('\n');
            string[] got = Encoding.UTF8.GetString(actual).Split('\n');
            for (int i = 0; i < Math.Min(want.Length, got.Length); i++) Assert.Equal(want[i], got[i]);
        }
        Assert.Equal(Convert.ToHexString(saved), Convert.ToHexString(expected));
    }

    private static string SourceFolder([System.Runtime.CompilerServices.CallerFilePath] string path = "") =>
        Path.GetDirectoryName(path)!;

    private static readonly Dictionary<string, string> Pattern = new() { ["pattern"] = Fixture.Pattern };

    [Fact]
    public void Times_and_awkward_text_on_one_thread()
    {
        byte[] got = Write(Input("p1.log", PatternLines, 1), "pattern", Pattern, DuplicateAttributes.First);
        Assert.Contains("\"2026-11-29\"", Encoding.UTF8.GetString(got), StringComparison.Ordinal);
        Assert.Contains("\uFFFD", Encoding.UTF8.GetString(got), StringComparison.Ordinal);
        Same("pattern-one-thread", got, whole: true);
    }

    [Fact]
    public void Times_and_awkward_text_in_parallel() =>
        Same("pattern-parallel", Write(Input("p2.log", PatternLines, 60), "pattern", Pattern, DuplicateAttributes.First), whole: false);

    [Theory]
    [InlineData(DuplicateAttributes.First)]
    [InlineData(DuplicateAttributes.Last)]
    [InlineData(DuplicateAttributes.Array)]
    public void Repeated_keys_and_unsorted_keys(DuplicateAttributes mode)
    {
        Same($"logfmt-{mode}-one-thread".ToLowerInvariant(), Write(Input("l1.log", LogfmtLines, 1), "logfmt", null, mode), whole: true);
        Same($"logfmt-{mode}-parallel".ToLowerInvariant(), Write(Input("l2.log", LogfmtLines, 60), "logfmt", null, mode), whole: false);
    }
}
