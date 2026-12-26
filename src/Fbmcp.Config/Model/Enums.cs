// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

// The names used in config files. Each maps 1:1 onto a native enum
// (see Native/NativeMapping.cs).
using System.Text.Json.Serialization;

namespace Fbmcp.Config.Model;

/// <summary>
/// What a run's inputs are: archives fbme opens, or (<c>file</c>, <c>xlsx</c>) files fbmcp-w reads
/// itself (docs/features/extraction.md).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArchiveKind>))]
public enum ArchiveKind
{
    [JsonStringEnumMemberName("zip")] Zip,
    [JsonStringEnumMemberName("cab")] Cab,
    [JsonStringEnumMemberName("zipWithCab")] ZipWithCab,
    [JsonStringEnumMemberName("cabWithZip")] CabWithZip,
    [JsonStringEnumMemberName("cabWithCab")] CabWithCab,

    /// <summary>Each input is the file to parse, not an archive.</summary>
    [JsonStringEnumMemberName("file")] File,

    /// <summary>Each input is an Excel workbook; each sheet is parsed as CSV.</summary>
    [JsonStringEnumMemberName("xlsx")] Xlsx,
}

/// <summary>What one row of a workflow is (docs/features/datasets.md). The portal picks its charts by it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DatasetShape>))]
public enum DatasetShape
{
    /// <summary>Something that happened at a time: log lines, incidents. The default.</summary>
    [JsonStringEnumMemberName("events")] Events,

    /// <summary>One thing as it is, with no time axis: a student, a device.</summary>
    [JsonStringEnumMemberName("records")] Records,

    /// <summary>A value measured at a time or for a period: a grade, a survey answer.</summary>
    [JsonStringEnumMemberName("measurements")] Measurements,
}

/// <summary>What a field of a dataset is for (docs/features/datasets.md).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FieldRole>))]
public enum FieldRole
{
    /// <summary>Identifies one thing (a student id); for links and drill-down, never charted.</summary>
    [JsonStringEnumMemberName("id")] Id,

    /// <summary>A value to group, filter and colour by.</summary>
    [JsonStringEnumMemberName("dimension")] Dimension,

    /// <summary>A number to add up, average or spread.</summary>
    [JsonStringEnumMemberName("measure")] Measure,

    /// <summary>The time of the row; the parser's time key.</summary>
    [JsonStringEnumMemberName("time")] Time,

    /// <summary>Free text, shown with the row only.</summary>
    [JsonStringEnumMemberName("text")] Text,

    /// <summary>Personal data: masked by fbmcp-c for everyone but admins, and never counted or charted.</summary>
    [JsonStringEnumMemberName("personal")] Personal,
}

/// <summary>How a measure is displayed by the portal.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FieldFormat>))]
public enum FieldFormat
{
    [JsonStringEnumMemberName("plain")] Plain,
    [JsonStringEnumMemberName("currency")] Currency,
    [JsonStringEnumMemberName("percent")] Percent,
    [JsonStringEnumMemberName("integer")] Whole,
    [JsonStringEnumMemberName("compact")] Compact,
    [JsonStringEnumMemberName("durationMs")] DurationMs,
}

/// <summary>Default aggregation for a measure field when none is specified.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FieldAgg>))]
public enum FieldAgg
{
    [JsonStringEnumMemberName("avg")] Avg,
    [JsonStringEnumMemberName("sum")] Sum,
    [JsonStringEnumMemberName("min")] Min,
    [JsonStringEnumMemberName("max")] Max,
    [JsonStringEnumMemberName("p50")] P50,
    [JsonStringEnumMemberName("p90")] P90,
    [JsonStringEnumMemberName("p95")] P95,
    [JsonStringEnumMemberName("count")] Count,
}

/// <summary>Whether higher values of a measure are better, worse, or neutral.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FieldPolarity>))]
public enum FieldPolarity
{
    [JsonStringEnumMemberName("higherBetter")] HigherBetter,
    [JsonStringEnumMemberName("lowerBetter")] LowerBetter,
    [JsonStringEnumMemberName("neutral")] Neutral,
}

/// <summary>Dedicated domain dashboard preset configured at ingestion time.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DashboardPreset>))]
public enum DashboardPreset
{
    [JsonStringEnumMemberName("monitoring")] Monitoring,
    [JsonStringEnumMemberName("schools")] Schools,
    [JsonStringEnumMemberName("hotels")] Hotels,
    [JsonStringEnumMemberName("financial")] Financial,
    [JsonStringEnumMemberName("real-estate")] RealEstate,
}

/// <summary>Visual severity tier for monitoring workflows.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DashboardSeverity>))]
public enum DashboardSeverity
{
    [JsonStringEnumMemberName("critical")] Critical,
    [JsonStringEnumMemberName("high")] High,
    [JsonStringEnumMemberName("medium")] Medium,
    [JsonStringEnumMemberName("low")] Low,
    [JsonStringEnumMemberName("info")] Info,
}

public static class ArchiveKinds
{
    /// <summary>True when fbme opens the inputs; false for plain files and workbooks.</summary>
    public static bool IsArchive(this ArchiveKind kind) => kind is not (ArchiveKind.File or ArchiveKind.Xlsx);
}

/// <summary>How extracted bytes reach fbmp. <c>auto</c> picks per file (docs/features/extraction.md).</summary>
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
    // Single-byte code pages: each byte is one character, turned into UTF-8 by fbmp.
    [JsonStringEnumMemberName("windows1250")] Windows1250,
    [JsonStringEnumMemberName("windows1251")] Windows1251,
    [JsonStringEnumMemberName("windows1252")] Windows1252,
    [JsonStringEnumMemberName("windows1253")] Windows1253,
    [JsonStringEnumMemberName("windows1254")] Windows1254,
    [JsonStringEnumMemberName("windows1255")] Windows1255,
    [JsonStringEnumMemberName("windows1256")] Windows1256,
    [JsonStringEnumMemberName("windows1257")] Windows1257,
    [JsonStringEnumMemberName("windows1258")] Windows1258,
    [JsonStringEnumMemberName("iso88591")] Iso88591,
    [JsonStringEnumMemberName("iso88592")] Iso88592,
    [JsonStringEnumMemberName("iso88597")] Iso88597,
    [JsonStringEnumMemberName("iso885915")] Iso885915,
}

/// <summary>What the bridge does when a record has the same attribute key twice.</summary>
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

/// <summary>What a cycle does with the analyzed archives (docs/features/cycles-and-backups.md).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BackupMode>))]
public enum BackupMode
{
    [JsonStringEnumMemberName("copy")] Copy,
    [JsonStringEnumMemberName("move")] Move,
}

/// <summary>Where a workflow finds the terminal of an archive (docs/features/terminals.md).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TerminalSource>))]
public enum TerminalSource
{
    [JsonStringEnumMemberName("none")] None,
    [JsonStringEnumMemberName("machineName")] MachineName,
    [JsonStringEnumMemberName("archiveName")] ArchiveName,
    [JsonStringEnumMemberName("archiveFile")] ArchiveFile,
}

/// <summary>What happens to an archive whose terminal cannot be found.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TerminalMissingAction>))]
public enum TerminalMissingAction
{
    /// <summary>The archive is left out of the run and counts as failed.</summary>
    [JsonStringEnumMemberName("fail")] Fail,

    /// <summary>The rows are reported with an empty terminal.</summary>
    [JsonStringEnumMemberName("empty")] Empty,

    /// <summary>The rows are reported with a fixed value.</summary>
    [JsonStringEnumMemberName("value")] Value,
}

/// <summary>How the terminal file is decoded before the regex runs on it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TerminalFileEncoding>))]
public enum TerminalFileEncoding
{
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("utf8")] Utf8,
    [JsonStringEnumMemberName("utf16le")] Utf16Le,
    [JsonStringEnumMemberName("utf16be")] Utf16Be,
    [JsonStringEnumMemberName("latin1")] Latin1,
}

/// <summary>
/// What a business rule measures (docs/features/rules.md). Counting lines is not a rule: the main filter, the summary
/// and the categories already count.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleKind>))]
public enum RuleKind
{
    [JsonStringEnumMemberName("duration")] Duration,
    [JsonStringEnumMemberName("sequence")] Sequence,
}

/// <summary>What a rule does when step 1 comes again while an instance is open for the same key.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleRestart>))]
public enum RuleRestart
{
    /// <summary>The open instance ends as abandoned; a new one starts.</summary>
    [JsonStringEnumMemberName("restart")] Restart,

    /// <summary>Both stay open; the next step goes to the oldest open instance.</summary>
    [JsonStringEnumMemberName("parallel")] Parallel,

    /// <summary>The new start is ignored.</summary>
    [JsonStringEnumMemberName("ignore")] Ignore,
}

/// <summary>How a rule step's line counts.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleStepMode>))]
public enum RuleStepMode
{
    /// <summary>The instance waits for this line.</summary>
    [JsonStringEnumMemberName("required")] Required,

    /// <summary>Missing when the next required step comes: the instance fails.</summary>
    [JsonStringEnumMemberName("expected")] Expected,

    /// <summary>Seen before the next required step: the instance fails.</summary>
    [JsonStringEnumMemberName("forbidden")] Forbidden,
}

/// <summary>How the rows of one bucket become one value (condition rules).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConditionAgg>))]
public enum ConditionAgg
{
    [JsonStringEnumMemberName("avg")] Avg,
    [JsonStringEnumMemberName("sum")] Sum,
    [JsonStringEnumMemberName("min")] Min,
    [JsonStringEnumMemberName("max")] Max,
    [JsonStringEnumMemberName("count")] Count,
}

/// <summary>The width of one step of a condition rule.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConditionBucket>))]
public enum ConditionBucket
{
    [JsonStringEnumMemberName("hour")] Hour,
    [JsonStringEnumMemberName("day")] Day,
    [JsonStringEnumMemberName("month")] Month,
}

/// <summary>Days a condition rule watches.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConditionWeekday>))]
public enum ConditionWeekday
{
    [JsonStringEnumMemberName("mon")] Mon,
    [JsonStringEnumMemberName("tue")] Tue,
    [JsonStringEnumMemberName("wed")] Wed,
    [JsonStringEnumMemberName("thu")] Thu,
    [JsonStringEnumMemberName("fri")] Fri,
    [JsonStringEnumMemberName("sat")] Sat,
    [JsonStringEnumMemberName("sun")] Sun,
}

/// <summary>Which side of the limit counts.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConditionOp>))]
public enum ConditionOp
{
    [JsonStringEnumMemberName("below")] Below,
    [JsonStringEnumMemberName("above")] Above,
}

/// <summary>What a limit is compared with.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConditionBase>))]
public enum ConditionBase
{
    [JsonStringEnumMemberName("fixed")] Fixed,
    [JsonStringEnumMemberName("usual")] Usual,
    [JsonStringEnumMemberName("lastYear")] LastYear,
}

/// <summary>How the portal draws a rule.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleLayout>))]
public enum RuleLayout
{
    [JsonStringEnumMemberName("periods")] Periods,
    [JsonStringEnumMemberName("groups")] Groups,
    [JsonStringEnumMemberName("trend")] Trend,
    [JsonStringEnumMemberName("change")] Change,
}

/// <summary>When the portal shows a rule.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleShow>))]
public enum RuleShow
{
    [JsonStringEnumMemberName("always")] Always,
    [JsonStringEnumMemberName("problems")] Problems,
    [JsonStringEnumMemberName("never")] Never,
}

/// <summary>What an outcome means.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleTone>))]
public enum RuleTone
{
    [JsonStringEnumMemberName("good")] Good,
    [JsonStringEnumMemberName("bad")] Bad,
    [JsonStringEnumMemberName("neutral")] Neutral,
}

/// <summary>How a rule's impact is worked out.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleImpactKind>))]
public enum RuleImpactKind
{
    [JsonStringEnumMemberName("sum")] Sum,
    [JsonStringEnumMemberName("change")] Change,
}

/// <summary>What a workflow's source is (docs/features/sources.md).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SourceKind>))]
public enum SourceKind
{
    /// <summary>A JSON API, read by fbma.</summary>
    [JsonStringEnumMemberName("api")] Api,

    /// <summary>A database, read by fbmq.</summary>
    [JsonStringEnumMemberName("db")] Db,

    /// <summary>A website or service with its own way in, fetched by a plug: a separate program (docs/features/plugs.md).</summary>
    [JsonStringEnumMemberName("plug")] Plug,
}

/// <summary>The unit of a time stored as a number. Maps 1:1 onto fbma's and fbmq's time units.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SourceTimeUnit>))]
public enum SourceTimeUnit
{
    [JsonStringEnumMemberName("seconds")] Seconds,
    [JsonStringEnumMemberName("milliseconds")] Milliseconds,
    [JsonStringEnumMemberName("microseconds")] Microseconds,
    [JsonStringEnumMemberName("nanoseconds")] Nanoseconds,
}

/// <summary>What an API response body holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiFormat>))]
public enum ApiFormat
{
    [JsonStringEnumMemberName("json")] Json,
    [JsonStringEnumMemberName("ndjson")] Ndjson,
}

/// <summary>How an API pages its records. Maps 1:1 onto fbma's paging kinds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApiPagingKind>))]
public enum ApiPagingKind
{
    [JsonStringEnumMemberName("none")] None,
    [JsonStringEnumMemberName("pageNumber")] PageNumber,
    [JsonStringEnumMemberName("offset")] Offset,
    [JsonStringEnumMemberName("nextToken")] NextToken,
    [JsonStringEnumMemberName("nextUrl")] NextUrl,
    [JsonStringEnumMemberName("linkHeader")] LinkHeader,
}
