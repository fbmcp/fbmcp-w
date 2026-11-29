// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// The names used in config files. Each maps 1:1 onto a native enum
// (see Native/NativeMapping.cs).
using System.Text.Json.Serialization;

namespace Fbmcp.Config.Model;

[JsonConverter(typeof(JsonStringEnumConverter<ArchiveKind>))]
public enum ArchiveKind
{
    [JsonStringEnumMemberName("zip")] Zip,
    [JsonStringEnumMemberName("cab")] Cab,
    [JsonStringEnumMemberName("zipWithCab")] ZipWithCab,
    [JsonStringEnumMemberName("cabWithZip")] CabWithZip,
    [JsonStringEnumMemberName("cabWithCab")] CabWithCab,
}

/// <summary>How extracted bytes reach fbmp. <c>auto</c> picks per file (docs/plan.md, 2.1).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExtractStrategy>))]
public enum ExtractStrategy
{
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("locations")] Locations,
    [JsonStringEnumMemberName("callback")] Callback,
    [JsonStringEnumMemberName("folder")] Folder,
}

[JsonConverter(typeof(JsonStringEnumConverter<FolderLayout>))]
public enum FolderLayout
{
    [JsonStringEnumMemberName("perArchive")] PerArchive,
    [JsonStringEnumMemberName("relativeToFolder")] RelativeToFolder,
    [JsonStringEnumMemberName("flat")] Flat,
}

[JsonConverter(typeof(JsonStringEnumConverter<OverwriteMode>))]
public enum OverwriteMode
{
    [JsonStringEnumMemberName("replace")] Replace,
    [JsonStringEnumMemberName("skip")] Skip,
    [JsonStringEnumMemberName("error")] Error,
    [JsonStringEnumMemberName("rename")] Rename,
}

[JsonConverter(typeof(JsonStringEnumConverter<InnerDetect>))]
public enum InnerDetect
{
    [JsonStringEnumMemberName("extension")] Extension,
    [JsonStringEnumMemberName("magic")] Magic,
}

[JsonConverter(typeof(JsonStringEnumConverter<InnerZipMode>))]
public enum InnerZipMode
{
    [JsonStringEnumMemberName("stream")] Stream,
    [JsonStringEnumMemberName("materialize")] Materialize,
}

[JsonConverter(typeof(JsonStringEnumConverter<IoMode>))]
public enum IoMode
{
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("read")] Read,
    [JsonStringEnumMemberName("map")] Map,
}

[JsonConverter(typeof(JsonStringEnumConverter<TextEncoding>))]
public enum TextEncoding
{
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("utf8")] Utf8,
    [JsonStringEnumMemberName("utf16le")] Utf16Le,
    [JsonStringEnumMemberName("utf16be")] Utf16Be,
}

/// <summary>What the bridge does when a record has the same attribute key twice (Q11).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DuplicateAttributes>))]
public enum DuplicateAttributes
{
    [JsonStringEnumMemberName("first")] First,
    [JsonStringEnumMemberName("last")] Last,
    [JsonStringEnumMemberName("array")] Array,
}

[JsonConverter(typeof(JsonStringEnumConverter<RemoteAuthType>))]
public enum RemoteAuthType
{
    [JsonStringEnumMemberName("bearer")] Bearer,
    [JsonStringEnumMemberName("apiKey")] ApiKey,
}
