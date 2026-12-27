// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections;
using System.Reflection;
using System.Text.Json;
using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbmcp.Native;
using Fbme;
using Fbmp;

namespace Fbmcp.Config.Tests;

/// <summary>
/// Native parity: every setting of fbme and fbmp has a config key, and every
/// config key reaches the native libraries.
/// </summary>
public class ParityTests
{
    private static readonly string[] ConfigStructs = ["fbme_context_options", "fbme_request", "fbmp_context_options", "fbmp_options"];

    [Fact]
    public void Every_native_settings_field_is_in_the_parity_table()
    {
        string abiPath = Path.Combine(AppContext.BaseDirectory, "runtimes", NativeLibraries.RuntimeIdentifier, "native", "abi.json");
        using var abi = JsonDocument.Parse(File.ReadAllText(abiPath));

        foreach (string name in ConfigStructs)
        {
            var cFields = abi.RootElement.GetProperty(name).GetProperty("fields").EnumerateObject().Select(f => f.Name).ToList();
            Assert.True(NativeParity.Structs.TryGetValue(name, out var table), $"{name} is not in NativeParity.Structs");
            Assert.Equal(cFields.Order(StringComparer.Ordinal), table!.Keys.Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Every_config_key_in_the_parity_table_exists()
    {
        var entries = NativeParity.Structs.Values.SelectMany(t => t.Values).Concat(NativeParity.Functions.Values);
        foreach (NativeParity.Entry e in entries)
        {
            Assert.True(e.ConfigPath is not null || e.SetBy is not null, "an entry needs a config key or a reason");
            if (e.ConfigPath is null) continue;
            Assert.True(ConfigPath.Resolve<WorkflowConfig>(e.ConfigPath.Split('.'), out string? error) is not null,
                $"{e.ConfigPath}: {error}");
        }
    }

    [Fact]
    public void Every_extract_and_parse_key_reaches_a_native_setting()
    {
        var mapped = NativeParity.Structs.Values.SelectMany(t => t.Values).Concat(NativeParity.Functions.Values)
            .Select(e => e.ConfigPath).OfType<string>().ToHashSet(StringComparer.Ordinal);

        var leaves = ConfigPath.AllLeafPaths<WorkflowConfig>()
            .Where(p => p.StartsWith("extract.", StringComparison.Ordinal) || p.StartsWith("parse.", StringComparison.Ordinal))
            // Filter nodes are compiled as a whole (NativeMapping.CompileFilter, tested separately).
            .Where(p => !p.StartsWith("parse.filter.", StringComparison.Ordinal))
            // fbmcp-w reads workbooks and skips leading rows itself (extract.kind xlsx, extract.skipRows), and reads
            // numbers itself (parse.decimal); no native library sees them.
            .Where(p => p is not ("extract.sheets" or "extract.skipRows" or "parse.decimal"));

        Assert.All(leaves, leaf => Assert.Contains(leaf, mapped));
    }

    /// <summary>A config where every extract and parse value differs from its default.</summary>
    private static WorkflowConfig EverythingSet() => new()
    {
        Id = "all",
        Extract = new ExtractConfig
        {
            Context = new ExtractContextConfig { Threads = 3, MaxOpenArchives = 4, MaxActiveArchives = 5, MaxInnerArchives = 6, MemoryBudgetMb = 7, MaxCpuPercent = 50, MemoryBudgetPercent = 60, MaxMemoryBudgetMb = 9 },
            Kind = ArchiveKind.CabWithZip,
            Format = "cab",
            InnerFormat = "zip",
            Folder = "logs",
            Match = new MatchConfig { Extensions = [".log"], Globs = ["*.log"], PathGlobs = ["a/*"], Recursive = true, CaseSensitive = true },
            Nested = new NestedConfig { InnerDetect = InnerDetect.Magic, InnerFolder = "inner", InnerZipMode = InnerZipMode.Materialize },
            Callback = new CallbackConfig { Serial = true, Chunked = false, ChunkSizeKb = 64, SkipCrcCheck = true },
            FolderOutput = new FolderOutputConfig { Layout = FolderLayout.Flat, Overwrite = OverwriteMode.Rename, SkipTimestamps = true, SkipAttributes = true, Durable = true },
            IoMode = IoMode.Map,
            Hints = new HintsConfig { ArchiveCount = 1, TotalBytes = 2, ExpectedEntries = 3 },
        },
        Parse = new ParseConfig
        {
            Context = new ParseContextConfig { Threads = 2, MemoryBudgetMb = 8, MaxCpuPercent = 40, MemoryBudgetPercent = 70, MaxMemoryBudgetMb = 10 },
            Options = new ParseOptionsConfig
            {
                CopyStrings = true,
                LineNumbers = false,
                Multiline = false,
                KeepMalformed = true,
                AssumeSorted = true,
                DefaultYear = 2020,
                MaxRecords = 9,
                Encoding = TextEncoding.Utf16Be,
            },
        },
    };

    [Fact]
    public void Every_fbme_request_property_is_set_from_the_config()
    {
        WorkflowConfig c = EverythingSet();
        FbmeRequest mapped = NativeMapping.ToFbmeRequest(c.Extract, ["a.cab"], FbmeOutputMode.Folder, "/tmp/out");

        AssertAllDiffer(mapped, new FbmeRequest { Archives = [] });
        Assert.Equal(7UL * 1024 * 1024, NativeMapping.ToFbmeContextOptions(c.Extract.Context).MemoryBudget);
        Assert.Equal(64UL * 1024, mapped.ChunkSize);
    }

    [Fact]
    public void Every_native_options_property_is_set_from_the_config()
    {
        WorkflowConfig c = EverythingSet();
        AssertAllDiffer(NativeMapping.ToFbmeContextOptions(c.Extract.Context), new FbmeContextOptions());
        AssertAllDiffer(NativeMapping.ToFbmpContextOptions(c.Parse.Context), new FbmpContextOptions());
        AssertAllDiffer(NativeMapping.ToFbmpSessionOptions(c.Parse.Options), new FbmpSessionOptions());
    }

    [Fact]
    public void Config_defaults_are_the_native_defaults()
    {
        var c = new WorkflowConfig();
        Assert.Equal(new FbmeContextOptions(), NativeMapping.ToFbmeContextOptions(c.Extract.Context));
        Assert.Equal(new FbmpContextOptions(), NativeMapping.ToFbmpContextOptions(c.Parse.Context));
        Assert.Equal(new FbmpSessionOptions(), NativeMapping.ToFbmpSessionOptions(c.Parse.Options));

        FbmeRequest r = NativeMapping.ToFbmeRequest(c.Extract, [], FbmeOutputMode.Locations);
        Assert.Equal(new FbmeRequest { Archives = [] } with { Extensions = r.Extensions, Globs = r.Globs, PathGlobs = r.PathGlobs }, r);
    }

    [Fact]
    public void Auto_has_no_single_output_mode()
    {
        Assert.Throws<ArgumentException>(() => NativeMapping.ToFbmeOutput(ExtractStrategy.Auto));
        Assert.Equal(FbmeOutputMode.Callback, NativeMapping.ToFbmeOutput(ExtractStrategy.Callback));
    }

    [Fact]
    public void The_fbmdr_config_always_reads_ndjson()
    {
        var report = new System.Text.Json.Nodes.JsonObject { ["reporters"] = new System.Text.Json.Nodes.JsonArray() };
        using var doc = JsonDocument.Parse(NativeMapping.ToFbmdrConfig(report));

        Assert.Equal("ndjson", doc.RootElement.GetProperty("input").GetProperty("format").GetString());
        Assert.Equal(2048, doc.RootElement.GetProperty("runtime").GetProperty("chunk_kb").GetInt32());
        Assert.False(report.ContainsKey("input"));
        Assert.False(report.ContainsKey("runtime"));
    }

    [Fact]
    public void The_fbmdr_config_preserves_explicit_chunk_kb()
    {
        var report = new System.Text.Json.Nodes.JsonObject
        {
            ["reporters"] = new System.Text.Json.Nodes.JsonArray(),
            ["runtime"] = new System.Text.Json.Nodes.JsonObject { ["chunk_kb"] = 4096 },
        };
        using var doc = JsonDocument.Parse(NativeMapping.ToFbmdrConfig(report));

        Assert.Equal(4096, doc.RootElement.GetProperty("runtime").GetProperty("chunk_kb").GetInt32());
    }

    private static void AssertAllDiffer<T>(T mapped, T defaults)
    {
        foreach (PropertyInfo p in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0 || p.Name == "EqualityContract") continue;
            object? a = p.GetValue(mapped);
            object? b = p.GetValue(defaults);
            bool same = a is IEnumerable ea and not string && b is IEnumerable eb and not string
                ? ea.Cast<object>().SequenceEqual(eb.Cast<object>())
                : Equals(a, b);
            Assert.False(same, $"{typeof(T).Name}.{p.Name} is not set from the config");
        }
    }
}
