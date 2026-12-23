// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Fbmcp.Config.Model;
using Fbmcp.Config.Store;

namespace Fbmcp.Config.Json;

/// <summary>
/// Source-generated JSON metadata for the config types. Unknown keys are errors, so a typo
/// in a config file is reported instead of silently ignored.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(InstanceConfig))]
[JsonSerializable(typeof(WorkflowConfig))]
[JsonSerializable(typeof(WorkflowRevision))]
[JsonSerializable(typeof(DatasetFieldConfig))]
[JsonSerializable(typeof(DeriveConfig))]
[JsonSerializable(typeof(DeriveDateDiffConfig))]
[JsonSerializable(typeof(ExpandConfig))]
[JsonSerializable(typeof(JsonObject))]
public sealed partial class ConfigJsonContext : JsonSerializerContext;

/// <summary>Shared JSON settings for config files.</summary>
public static class ConfigJson
{
    /// <summary>How config files are read into a node tree: comments and trailing commas allowed.</summary>
    public static JsonDocumentOptions DocumentOptions { get; } = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static JsonNodeOptions NodeOptions { get; } = new() { PropertyNameCaseInsensitive = false };

    public static ConfigJsonContext Context => ConfigJsonContext.Default;
}
