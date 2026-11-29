// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fbmcp.Config.Json;

/// <summary>
/// fbmp takes every parser setting as a string. Config files may write numbers, booleans,
/// or lists of strings (joined with commas, as fbmp expects for time_keys and columns).
/// </summary>
public sealed class ParserSettingsConverter : JsonConverter<Dictionary<string, string>>
{
    public override Dictionary<string, string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("parser settings must be an object");
        }
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string key = reader.GetString()!;
            reader.Read();
            result[key] = reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString()!,
                JsonTokenType.Number => Encoding(ref reader),
                JsonTokenType.True => "true",
                JsonTokenType.False => "false",
                JsonTokenType.StartArray => ReadList(ref reader, key),
                _ => throw new JsonException($"parser setting '{key}' must be a string, number, boolean or list of strings"),
            };
        }
        return result;

        static string Encoding(ref Utf8JsonReader r) => System.Text.Encoding.UTF8.GetString(r.ValueSpan);
    }

    private static string ReadList(ref Utf8JsonReader reader, string key)
    {
        var items = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException($"parser setting '{key}': list items must be strings");
            }
            string item = reader.GetString()!;
            if (item.Contains(',', StringComparison.Ordinal))
            {
                throw new JsonException($"parser setting '{key}': a list item cannot contain a comma");
            }
            items.Add(item);
        }
        return string.Join(',', items);
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, string> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (k, v) in value)
        {
            writer.WriteString(k, v);
        }
        writer.WriteEndObject();
    }
}

/// <summary>A point in time as nanoseconds since 1970: an ISO 8601 string or an integer.</summary>
public sealed class TimestampNsConverter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.GetInt64();
        }
        if (reader.TokenType == JsonTokenType.String
            && DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t))
        {
            return (t.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) * 100;
        }
        throw new JsonException("a time must be an ISO 8601 string or nanoseconds since 1970");
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
    {
        // Readable when it is exact in .NET ticks and in range; else the raw number.
        if (value is not (long.MinValue or long.MaxValue) && value % 100 == 0)
        {
            writer.WriteStringValue(
                new DateTimeOffset(DateTimeOffset.UnixEpoch.Ticks + value / 100, TimeSpan.Zero)
                    .ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFZ", CultureInfo.InvariantCulture));
        }
        else
        {
            writer.WriteNumberValue(value);
        }
    }
}
