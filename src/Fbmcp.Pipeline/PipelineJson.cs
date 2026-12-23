// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Fbmcp.Pipeline;

/// <summary>
/// Everything needed to understand and repeat a run (docs/data-flow.md): the result, the
/// effective config with <c>${env:}</c> references in place, and where each value came from.
/// </summary>
public sealed record RunRecord
{
    public RunResult Result { get; init; } = new();
    public JsonObject Config { get; init; } = [];
    public IReadOnlyDictionary<string, string> Sources { get; init; } = new Dictionary<string, string>();
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(RunRecord))]
[JsonSerializable(typeof(CursorFile))]
[JsonSerializable(typeof(RunResult))]
[JsonSerializable(typeof(FileResult))]
[JsonSerializable(typeof(ArchiveResult))]
[JsonSerializable(typeof(RunStatus))]
[JsonSerializable(typeof(TerminalResult))]
public sealed partial class PipelineJsonContext : JsonSerializerContext;
