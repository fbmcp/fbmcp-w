// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fbmcp.Config.Model;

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

/// <summary>
/// Accepts either shorthand role strings (<c>"dimension"</c>) or rich field objects (<c>{"role":"measure","unit":"GBP"}</c>)
/// inside <c>dataset.fields</c>. A value given as a plain string is written back as one, so a config round-trips
/// unchanged and its hash does not move.
/// </summary>
public sealed class DatasetFieldsConverter : JsonConverter<Dictionary<string, DatasetFieldConfig>>
{
    public override Dictionary<string, DatasetFieldConfig> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("dataset.fields must be an object");
        }
        var result = new Dictionary<string, DatasetFieldConfig>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string key = reader.GetString()!;
            reader.Read();
            result[key] = reader.TokenType switch
            {
                JsonTokenType.String => new DatasetFieldConfig { Role = ParseRole(reader.GetString()!, key) },
                JsonTokenType.StartObject => ReadObject(ref reader, key),
                _ => throw new JsonException($"dataset.fields['{key}'] must be a role string or an object"),
            };
        }
        return result;
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, DatasetFieldConfig> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (k, v) in value)
        {
            if (v.IsShorthand)
            {
                writer.WriteString(k, RoleName(v.Role));
                continue;
            }
            writer.WriteStartObject(k);
            writer.WriteString("role", RoleName(v.Role));
            if (v.Label is not null) writer.WriteString("label", v.Label);
            if (v.Unit is not null) writer.WriteString("unit", v.Unit);
            if (v.Format is { } fmt) writer.WriteString("format", FormatName(fmt));
            if (v.DefaultAgg is { } agg) writer.WriteString("defaultAgg", AggName(agg));
            if (v.Polarity is { } pol) writer.WriteString("polarity", PolarityName(pol));
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static DatasetFieldConfig ReadObject(ref Utf8JsonReader reader, string field)
    {
        FieldRole? role = null;
        string? label = null, unit = null;
        FieldFormat? format = null;
        FieldAgg? defaultAgg = null;
        FieldPolarity? polarity = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string prop = reader.GetString()!;
            reader.Read();
            switch (prop)
            {
                case "role":
                    if (reader.TokenType != JsonTokenType.String)
                        throw new JsonException($"dataset.fields['{field}'].role must be a string");
                    role = ParseRole(reader.GetString()!, field);
                    break;
                case "label":
                    label = ReadNullableString(ref reader, field, "label");
                    break;
                case "unit":
                    unit = ReadNullableString(ref reader, field, "unit");
                    break;
                case "format":
                    format = reader.TokenType == JsonTokenType.Null ? null : ParseFormat(ReadString(ref reader, field, "format"), field);
                    break;
                case "defaultAgg":
                    defaultAgg = reader.TokenType == JsonTokenType.Null ? null : ParseAgg(ReadString(ref reader, field, "defaultAgg"), field);
                    break;
                case "polarity":
                    polarity = reader.TokenType == JsonTokenType.Null ? null : ParsePolarity(ReadString(ref reader, field, "polarity"), field);
                    break;
                default:
                    throw new JsonException($"Unknown property '{prop}' on dataset.fields['{field}']");
            }
        }
        if (role is not { } r)
            throw new JsonException($"dataset.fields['{field}'] requires 'role'");
        return new DatasetFieldConfig
        {
            Role = r,
            Label = label,
            Unit = unit,
            Format = format,
            DefaultAgg = defaultAgg,
            Polarity = polarity,
        };
    }

    private static string? ReadNullableString(ref Utf8JsonReader r, string field, string prop) =>
        r.TokenType == JsonTokenType.Null ? null : ReadString(ref r, field, prop);

    private static string ReadString(ref Utf8JsonReader r, string field, string prop) =>
        r.TokenType == JsonTokenType.String ? r.GetString()! : throw new JsonException($"dataset.fields['{field}'].{prop} must be a string");

    private static FieldRole ParseRole(string s, string field) => s switch
    {
        "id" => FieldRole.Id,
        "dimension" => FieldRole.Dimension,
        "measure" => FieldRole.Measure,
        "time" => FieldRole.Time,
        "text" => FieldRole.Text,
        "personal" => FieldRole.Personal,
        _ => throw new JsonException($"dataset.fields['{field}']: unknown role '{s}'"),
    };

    private static string RoleName(FieldRole r) => r switch
    {
        FieldRole.Id => "id",
        FieldRole.Dimension => "dimension",
        FieldRole.Measure => "measure",
        FieldRole.Time => "time",
        FieldRole.Text => "text",
        FieldRole.Personal => "personal",
        _ => "text",
    };

    private static FieldFormat ParseFormat(string s, string field) => s switch
    {
        "plain" => FieldFormat.Plain,
        "currency" => FieldFormat.Currency,
        "percent" => FieldFormat.Percent,
        "integer" => FieldFormat.Whole,
        "compact" => FieldFormat.Compact,
        "durationMs" => FieldFormat.DurationMs,
        _ => throw new JsonException($"dataset.fields['{field}']: unknown format '{s}'"),
    };

    private static string FormatName(FieldFormat f) => f switch
    {
        FieldFormat.Plain => "plain",
        FieldFormat.Currency => "currency",
        FieldFormat.Percent => "percent",
        FieldFormat.Whole => "integer",
        FieldFormat.Compact => "compact",
        FieldFormat.DurationMs => "durationMs",
        _ => "plain",
    };

    private static FieldAgg ParseAgg(string s, string field) => s switch
    {
        "avg" => FieldAgg.Avg,
        "sum" => FieldAgg.Sum,
        "min" => FieldAgg.Min,
        "max" => FieldAgg.Max,
        "p50" => FieldAgg.P50,
        "p90" => FieldAgg.P90,
        "p95" => FieldAgg.P95,
        "count" => FieldAgg.Count,
        _ => throw new JsonException($"dataset.fields['{field}']: unknown defaultAgg '{s}'"),
    };

    private static string AggName(FieldAgg a) => a switch
    {
        FieldAgg.Avg => "avg",
        FieldAgg.Sum => "sum",
        FieldAgg.Min => "min",
        FieldAgg.Max => "max",
        FieldAgg.P50 => "p50",
        FieldAgg.P90 => "p90",
        FieldAgg.P95 => "p95",
        FieldAgg.Count => "count",
        _ => "avg",
    };

    private static FieldPolarity ParsePolarity(string s, string field) => s switch
    {
        "higherBetter" => FieldPolarity.HigherBetter,
        "lowerBetter" => FieldPolarity.LowerBetter,
        "neutral" => FieldPolarity.Neutral,
        _ => throw new JsonException($"dataset.fields['{field}']: unknown polarity '{s}'"),
    };

    private static string PolarityName(FieldPolarity p) => p switch
    {
        FieldPolarity.HigherBetter => "higherBetter",
        FieldPolarity.LowerBetter => "lowerBetter",
        FieldPolarity.Neutral => "neutral",
        _ => "neutral",
    };
}

/// <summary>
/// <c>dataset.key</c>: one field name, or a list of them. One field is written back as a plain string, so configs
/// with a single key keep their hash.
/// </summary>
public sealed class DatasetKeyConverter : JsonConverter<List<string>>
{
    public override List<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return [reader.GetString()!];
        }
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("dataset.key must be a field name or a list of field names");
        }
        var keys = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException("dataset.key must be a list of field names");
            }
            keys.Add(reader.GetString()!);
        }
        return keys;
    }

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
    {
        if (value.Count == 1)
        {
            writer.WriteStringValue(value[0]);
            return;
        }
        writer.WriteStartArray();
        foreach (string k in value) writer.WriteStringValue(k);
        writer.WriteEndArray();
    }
}
