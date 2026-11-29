// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Fbmcp.Config.Model;
using Fbmcp.Native.Fbmp;

namespace Fbmcp.Pipeline;

/// <summary>Where a file's records come from, written as the record's <c>source</c>.</summary>
public sealed record FileSource(string Archive, string InnerArchive, string Path);

/// <summary>
/// Writes fbmp records as NDJSON lines for fbmdr (docs/plan.md, 2.2):
/// <code>{"ts":…,"has_time":…,"line":…,"offset":…,"source":{…},"attrs":{…}}</code>
/// <c>raw</c> is added with bridge.includeRaw, <c>flags</c> when fbmp set any. Text that is not
/// valid UTF-8 is written with replacement characters instead of failing the run.
/// </summary>
internal sealed class NdjsonRecordWriter
{
    private static readonly JsonWriterOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        SkipValidation = false,
    };

    private readonly BridgeConfig _bridge;

    public NdjsonRecordWriter(BridgeConfig bridge) => _bridge = bridge;

    /// <summary>Writes every record of <paramref name="results"/>. Calls <paramref name="afterRecord"/> after each line; it returns false to stop.</summary>
    public long Write(FbmpResults results, FileSource source, IBufferWriter<byte> output, Func<bool> afterRecord)
    {
        long written = 0;
        using var w = new Utf8JsonWriter(output, Options);
        int count = results.Count;
        for (int i = 0; i < count; i++)
        {
            WriteRecord(w, results[i], source);
            w.Flush();
            output.Write("\n"u8);
            w.Reset(output);
            written++;
            if (!afterRecord())
            {
                break;
            }
        }
        return written;
    }

    private void WriteRecord(Utf8JsonWriter w, FbmpRecord r, FileSource source)
    {
        w.WriteStartObject();
        if (r.HasTime)
        {
            w.WriteNumber("ts"u8, r.TimestampNs);
        }
        else
        {
            w.WriteNull("ts"u8);
        }
        w.WriteBoolean("has_time"u8, r.HasTime);
        w.WriteNumber("line"u8, r.LineNumber);
        w.WriteNumber("offset"u8, r.ByteOffset);
        if (r.Flags != 0)
        {
            w.WriteNumber("flags"u8, r.Flags);
        }
        if (_bridge.IncludeRaw)
        {
            WriteText(w, "raw"u8, r.Raw);
        }

        w.WriteStartObject("source"u8);
        w.WriteString("archive"u8, source.Archive);
        if (source.InnerArchive.Length > 0)
        {
            w.WriteString("inner"u8, source.InnerArchive);
        }
        w.WriteString("path"u8, source.Path);
        w.WriteEndObject();

        w.WriteStartObject("attrs"u8);
        WriteAttributes(w, r);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private void WriteAttributes(Utf8JsonWriter w, FbmpRecord r)
    {
        int n = r.AttributeCount;
        for (int a = 0; a < n; a++)
        {
            FbmpKeyValue attr = r.GetAttribute(a);
            switch (_bridge.DuplicateAttributes)
            {
                case DuplicateAttributes.First:
                    if (!KeyBefore(r, attr.Key, a))
                    {
                        WriteText(w, attr.Key, attr.Value);
                    }
                    break;
                case DuplicateAttributes.Last:
                    if (!KeyAfter(r, attr.Key, a))
                    {
                        WriteText(w, attr.Key, attr.Value);
                    }
                    break;
                default:
                    if (KeyBefore(r, attr.Key, a))
                    {
                        break;
                    }
                    if (!KeyAfter(r, attr.Key, a))
                    {
                        WriteText(w, attr.Key, attr.Value);
                        break;
                    }
                    WritePropertyName(w, attr.Key);
                    w.WriteStartArray();
                    for (int b = a; b < n; b++)
                    {
                        FbmpKeyValue other = r.GetAttribute(b);
                        if (other.Key.SequenceEqual(attr.Key))
                        {
                            WriteValue(w, other.Value);
                        }
                    }
                    w.WriteEndArray();
                    break;
            }
        }
    }

    private static bool KeyBefore(FbmpRecord r, ReadOnlySpan<byte> key, int a)
    {
        for (int b = 0; b < a; b++)
        {
            if (r.GetAttribute(b).Key.SequenceEqual(key)) return true;
        }
        return false;
    }

    private static bool KeyAfter(FbmpRecord r, ReadOnlySpan<byte> key, int a)
    {
        for (int b = a + 1; b < r.AttributeCount; b++)
        {
            if (r.GetAttribute(b).Key.SequenceEqual(key)) return true;
        }
        return false;
    }

    private static void WriteText(Utf8JsonWriter w, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        WritePropertyName(w, key);
        WriteValue(w, value);
    }

    private static void WritePropertyName(Utf8JsonWriter w, ReadOnlySpan<byte> key)
    {
        if (Utf8.IsValid(key)) w.WritePropertyName(key);
        else w.WritePropertyName(Encoding.UTF8.GetString(key));
    }

    private static void WriteValue(Utf8JsonWriter w, ReadOnlySpan<byte> value)
    {
        if (Utf8.IsValid(value)) w.WriteStringValue(value);
        else w.WriteStringValue(Encoding.UTF8.GetString(value));
    }
}
