// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Fbmcp.Pipeline.Sandbox;

/// <summary>The sandbox's stdin request and stdout result (docs/features/sandbox.md).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    // Workflow files may hold comments and trailing commas (ConfigJson); a pasted one may too.
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(SandboxResult))]
[JsonSerializable(typeof(SandboxInput))]
[JsonSerializable(typeof(string))]
public sealed partial class SandboxJsonContext : JsonSerializerContext;

/// <summary>What <c>fbmcp sandbox</c> reads on stdin: the config and the machine name, never the logs.</summary>
public sealed record SandboxInput
{
    public JsonObject Workflow { get; init; } = [];
    public string? MachineName { get; init; }
}
