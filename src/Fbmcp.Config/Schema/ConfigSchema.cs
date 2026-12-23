// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using Fbmcp.Config.Json;
using Fbmcp.Config.Model;

namespace Fbmcp.Config.Schema;

/// <summary>
/// JSON Schemas of the config files, made from the model so they cannot drift from it.
/// The checked-in copies in docs/schema/ are compared against these by a test.
/// </summary>
public static class ConfigSchema
{
    public const string InstanceFileName = "fbmcp.schema.json";
    public const string WorkflowFileName = "workflow.schema.json";

    public static string Instance() => Build(ConfigJson.Context.InstanceConfig, "fbmcp-w instance config (fbmcp.json)");

    public static string Workflow() => Build(ConfigJson.Context.WorkflowConfig, "fbmcp-w workflow config (workflows/<id>.json)");

    private static string Build(JsonTypeInfo typeInfo, string title)
    {
        var options = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = Transform,
        };
        JsonNode schema = JsonSchemaExporter.GetJsonSchemaAsNode(typeInfo, options);
        var root = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = title,
        };
        foreach (var (key, value) in schema.AsObject().ToList())
        {
            schema.AsObject().Remove(key);
            root[key] = value;
        }
        return root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + "\n";
    }

    private static JsonNode Transform(JsonSchemaExporterContext context, JsonNode schema)
    {
        Type type = context.TypeInfo.Type;
        JsonPropertyInfo? prop = context.PropertyInfo;

        // Custom converters export as "any"; describe what they really accept.
        if (prop?.AttributeProvider is MemberInfo member && member.DeclaringType == typeof(TimeRangeConfig))
        {
            schema = new JsonObject { ["type"] = new JsonArray("string", "integer") };
        }
        else if (type == typeof(Dictionary<string, string>) && prop?.Name == "settings")
        {
            schema = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = new JsonObject
                {
                    ["type"] = new JsonArray("string", "number", "boolean", "array"),
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
            };
        }
        else if (type == typeof(Dictionary<string, DatasetFieldConfig>) && prop?.Name == "fields")
        {
            var roleEnum = new JsonArray("id", "dimension", "measure", "time", "text", "personal");
            schema = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = new JsonObject
                {
                    ["oneOf"] = new JsonArray(
                        (JsonNode)new JsonObject { ["type"] = "string", ["enum"] = roleEnum },
                        (JsonNode)new JsonObject
                        {
                            ["type"] = "object",
                            ["required"] = new JsonArray("role"),
                            ["additionalProperties"] = false,
                            ["properties"] = new JsonObject
                            {
                                ["role"] = new JsonObject { ["type"] = "string", ["enum"] = (JsonArray)roleEnum.DeepClone() },
                                ["label"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                                ["unit"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                                ["format"] = new JsonObject
                                {
                                    ["type"] = new JsonArray("string", "null"),
                                    ["enum"] = new JsonArray("plain", "currency", "percent", "integer", "compact", "durationMs", null),
                                },
                                ["defaultAgg"] = new JsonObject
                                {
                                    ["type"] = new JsonArray("string", "null"),
                                    ["enum"] = new JsonArray("avg", "sum", "min", "max", "p50", "p90", "p95", "count", null),
                                },
                                ["polarity"] = new JsonObject
                                {
                                    ["type"] = new JsonArray("string", "null"),
                                    ["enum"] = new JsonArray("higherBetter", "lowerBetter", "neutral", null),
                                },
                            },
                        }),
                },
            };
        }
        else if (type == typeof(List<string>) && prop?.Name == "key" && prop.DeclaringType == typeof(DatasetConfig))
        {
            schema = new JsonObject
            {
                ["oneOf"] = new JsonArray(
                    (JsonNode)new JsonObject { ["type"] = "string" },
                    (JsonNode)new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["minItems"] = 1 },
                    (JsonNode)new JsonObject { ["type"] = "null" }),
            };
        }
        else if (prop?.Name == "decimal" && prop.DeclaringType == typeof(ParseConfig))
        {
            schema = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(".", ","), ["default"] = "." };
        }
        else if (type == typeof(JsonObject))
        {
            schema = new JsonObject { ["type"] = "object" };
        }

        if (schema is JsonObject obj && prop?.AttributeProvider?.GetCustomAttributes(typeof(DescriptionAttribute), false)
                .OfType<DescriptionAttribute>().FirstOrDefault() is { } d)
        {
            obj["description"] = d.Description;
        }
        if (schema is JsonObject o && context.TypeInfo.Kind == JsonTypeInfoKind.Object && context.TypeInfo.Type != typeof(JsonObject))
        {
            o["additionalProperties"] = false;
        }
        return schema;
    }
}
