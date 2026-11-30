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
public sealed record FileSource(string Archive, string InnerArchive, string Path, string Terminal = "");

/// <summary>The run's values on every row (docs/plan.md, 10.3), written as the record's <c>run</c>.</summary>
public sealed record RowContext
{
    public string Instance { get; init; } = "";
    public string CycleId { get; init; } = "";
    public string BackupDir { get; init; } = "";
    public string Workflow { get; init; } = "";
    public long? Revision { get; init; }
    public string ConfigHash { get; init; } = "";
    public string RunId { get; init; } = "";

    /// <summary>The <c>run</c> object as JSON, written once and copied into every record.</summary>
    public byte[] ToJson()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("instance"u8, Instance);
            w.WriteString("cycle_id"u8, CycleId);
            w.WriteString("backup_dir"u8, BackupDir);
            w.WriteString("workflow"u8, Workflow);
            if (Revision is { } r) w.WriteNumber("revision"u8, r);
            else w.WriteNull("revision"u8);
            w.WriteString("config_hash"u8, ConfigHash);
            w.WriteString("id"u8, RunId);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }
}

/// <summary>
/// Writes fbmp records as NDJSON lines for fbmdr (docs/plan.md, 2.2):
/// <code>{"ts":…,"has_time":…,"date":…,"time":…,"line":…,"offset":…,"raw":…,"run":{…},"source":{…},"attrs":{…},"attrs_json":"…","hash":{"row":…,"sim":…,"version":1}}</code>
/// <c>flags</c> is added when fbmp set any. <c>date</c> and <c>time</c> are the timestamp's
/// wall-clock date and time (docs/plan.md, 10.3). Text that is not valid UTF-8 is written with
/// replacement characters instead of failing the run.
/// </summary>
internal sealed class NdjsonRecordWriter
{
    private static readonly JsonWriterOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        SkipValidation = false,
    };

    private readonly BridgeConfig _bridge;
    private readonly byte[] _run;

    public NdjsonRecordWriter(BridgeConfig bridge, RowContext? row = null)
    {
        _bridge = bridge;
        _run = (row ?? new RowContext()).ToJson();
    }

    /// <summary>Writes every record of <paramref name="results"/>. Calls <paramref name="afterRecord"/> after each line; it returns false to stop.</summary>
    public long Write(FbmpResults results, FileSource source, IBufferWriter<byte> output, Func<bool> afterRecord)
    {
        long written = 0;
        using var w = new Utf8JsonWriter(output, Options);
        var attrs = new ArrayBufferWriter<byte>(1024);
        using var attrsWriter = new Utf8JsonWriter(attrs, Options);
        int count = results.Count;
        for (int i = 0; i < count; i++)
        {
            WriteRecord(w, results[i], source, attrs, attrsWriter);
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

    private void WriteRecord(Utf8JsonWriter w, FbmpRecord r, FileSource source, ArrayBufferWriter<byte> attrs, Utf8JsonWriter attrsWriter)
    {
        // The attributes first, into a scratch buffer: they are written twice (as an object and as JSON
        // text for the event_attrs column) and hashed (docs/plan.md, 10.3).
        attrs.ResetWrittenCount();
        attrsWriter.Reset(attrs);
        attrsWriter.WriteStartObject();
        WriteAttributes(attrsWriter, r);
        attrsWriter.WriteEndObject();
        attrsWriter.Flush();
        ReadOnlySpan<byte> attrsJson = attrs.WrittenSpan;

        long? ts = r.HasTime ? r.TimestampNs : null;
        string? date = null, time = null;
        if (r.HasTime && ToDateTime(r.TimestampNs) is { } t)
        {
            date = t.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            time = t.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        }
        // As WriteValue writes it: invalid UTF-8 becomes replacement characters.
        string raw = Encoding.UTF8.GetString(r.Raw);

        w.WriteStartObject();
        if (ts is { } tsValue)
        {
            w.WriteNumber("ts"u8, tsValue);
        }
        else
        {
            w.WriteNull("ts"u8);
        }
        w.WriteBoolean("has_time"u8, r.HasTime);
        if (date is not null)
        {
            w.WriteString("date"u8, date);
            w.WriteString("time"u8, time);
        }
        else
        {
            w.WriteNull("date"u8);
            w.WriteNull("time"u8);
        }
        w.WriteNumber("line"u8, r.LineNumber);
        w.WriteNumber("offset"u8, r.ByteOffset);
        if (r.Flags != 0)
        {
            w.WriteNumber("flags"u8, r.Flags);
        }
        w.WriteString("raw"u8, raw);

        w.WritePropertyName("run"u8);
        w.WriteRawValue(_run, skipInputValidation: true);

        w.WriteStartObject("source"u8);
        w.WriteString("archive"u8, source.Archive);
        w.WriteString("inner"u8, source.InnerArchive);
        w.WriteString("path"u8, source.Path);
        w.WriteString("terminal"u8, source.Terminal);
        w.WriteEndObject();

        w.WritePropertyName("attrs"u8);
        w.WriteRawValue(attrsJson, skipInputValidation: true);
        w.WriteString("attrs_json"u8, attrsJson);

        w.WriteStartObject("hash"u8);
        w.WriteString("row"u8, RowHashes.RowHash(attrsJson, date, source.Path, source.InnerArchive, checked((long)r.LineNumber), raw, source.Terminal, time, ts));
        w.WriteNumber("sim"u8, RowHashes.SimHash(attrsJson, source.Path, raw, source.Terminal));
        w.WriteNumber("version"u8, RowHashes.Version);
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

    /// <summary>fbmp's timestamp as a date and time, or null when it is out of range.</summary>
    internal static DateTime? ToDateTime(long ns)
    {
        long ticks = ns / 100;
        long max = DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks;
        long min = -DateTime.UnixEpoch.Ticks;
        return ticks < min || ticks > max ? null : DateTime.UnixEpoch.AddTicks(ticks);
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
