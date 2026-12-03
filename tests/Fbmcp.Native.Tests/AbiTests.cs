// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Fbmcp.Native.Fbme;
using Fbmcp.Native.Fbmp;

namespace Fbmcp.Native.Tests;

/// <summary>
/// Compares every mirrored struct with the C layout printed by scripts/abi_probe.c.
/// A field added, removed or moved in a C header fails here.
/// </summary>
public class AbiTests
{
    public static TheoryData<string, Type> Structs => new()
    {
        { "fbme_context_options", typeof(FbmeContextOptionsNative) },
        { "fbme_license_info", typeof(FbmeLicenseInfoNative) },
        { "fbme_request", typeof(FbmeRequestNative) },
        { "fbme_byte_range", typeof(FbmeByteRangeNative) },
        { "fbme_file_record", typeof(FbmeFileRecordNative) },
        { "fbmp_str", typeof(FbmpStrNative) },
        { "fbmp_record", typeof(FbmpRecordNative) },
        { "fbmp_options", typeof(FbmpOptionsNative) },
        { "fbmp_context_options", typeof(FbmpContextOptionsNative) },
        { "fbmp_license_info", typeof(FbmpLicenseInfoNative) },
        { "fbmp_input_desc", typeof(FbmpInputDescNative) },
        { "fbmp_span", typeof(FbmpSpanNative) },
        { "fbmp_attr_span", typeof(FbmpAttrSpanNative) },
        { "fbmp_batch_view", typeof(FbmpBatchViewNative) },
    };

    private static readonly JsonElement Abi = LoadAbi();

    [Theory]
    [MemberData(nameof(Structs))]
    public void Struct_matches_the_C_layout(string cName, Type type)
    {
        Assert.True(Abi.TryGetProperty(cName, out JsonElement c), $"{cName} is missing from abi.json");

        Assert.Equal(c.GetProperty("size").GetInt32(), Marshal.SizeOf(type));

        var cFields = c.GetProperty("fields").EnumerateObject().ToList();
        var csFields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.Equal(cFields.Select(f => Pascal(f.Name)), csFields.Select(f => f.Name));

        foreach (JsonProperty f in cFields)
        {
            int offset = Marshal.OffsetOf(type, Pascal(f.Name)).ToInt32();
            Assert.True(f.Value.GetInt32() == offset, $"{cName}.{f.Name}: C offset {f.Value.GetInt32()}, C# offset {offset}");
        }
    }

    [Fact]
    public void Every_probed_struct_is_mirrored()
    {
        var mirrored = Structs.Select(row => (string)row[0]).ToHashSet();
        Assert.All(Abi.EnumerateObject(), p => Assert.Contains(p.Name, mirrored));
    }

    private static string Pascal(string snake) =>
        string.Concat(snake.Split('_').Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    private static JsonElement LoadAbi()
    {
        string path = Path.Combine(TestPaths.NativeDir, "abi.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }
}
