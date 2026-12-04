// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Fbmcp.Config.Schema;

namespace Fbmcp.Config.Tests;

public class SchemaTests
{
    [Theory]
    [InlineData(ConfigSchema.InstanceFileName)]
    [InlineData(ConfigSchema.WorkflowFileName)]
    public void The_checked_in_schemas_are_up_to_date(string file)
    {
        string expected = file == ConfigSchema.InstanceFileName ? ConfigSchema.Instance() : ConfigSchema.Workflow();
        string path = Path.Combine(TestFiles.RepoRoot, "docs", "schema", file);

        // Line endings aside: git may check the file out with CRLF on Windows.
        Assert.True(File.Exists(path) && File.ReadAllText(path).ReplaceLineEndings("\n") == expected.ReplaceLineEndings("\n"),
            $"{path} is out of date. Regenerate it: dotnet run --project src/Fbmcp.Cli -- config schema {(file == ConfigSchema.InstanceFileName ? "instance" : "workflow")} > docs/schema/{file}");
    }

    [Fact]
    public void The_workflow_schema_rejects_unknown_keys_and_has_descriptions()
    {
        using var doc = JsonDocument.Parse(ConfigSchema.Workflow());
        JsonElement root = doc.RootElement;

        Assert.False(root.GetProperty("additionalProperties").GetBoolean());
        JsonElement extract = root.GetProperty("properties").GetProperty("extract");
        Assert.Contains("fbme", extract.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Equal("object", root.GetProperty("properties").GetProperty("report").GetProperty("type").GetString());
    }
}
