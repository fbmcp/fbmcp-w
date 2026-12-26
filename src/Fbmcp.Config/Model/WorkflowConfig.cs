// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Fbmcp.Config.Json;

namespace Fbmcp.Config.Model;

/// <summary>
/// One workflow (<c>workflows/&lt;id&gt;.json</c>): one section per library.
/// Defaults are the native libraries' own defaults.
/// </summary>
public sealed record WorkflowConfig
{
    /// <summary>The only config format version fbmcp-w reads and writes.</summary>
    public const int CurrentSchemaVersion = 10;

    [JsonPropertyName("$schema")]
    [Description("Optional link to the JSON Schema, for editors. Ignored by fbmcp-w.")]
    public string? Schema { get; set; }

    [Description("The config format version. Must be 10.")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [Description("The workflow id. Must match the file name.")]
    public string Id { get; set; } = "";

    [Description("Set by fbmcp-w when it writes the file. The history is authoritative. Not part of the hash.")]
    public long Revision { get; set; }

    public string? Description { get; set; }

    [Description("Where the records come from when it is not archives or files: an API (fbma) or a database (fbmq). Null: archives and files (extract and parse.parser).")]
    public SourceConfig? Source { get; set; }

    [Description("fbme: which archives and files to extract, and how.")]
    public ExtractConfig Extract { get; set; } = new();

    [Description("fbmp: how to parse the extracted files.")]
    public ParseConfig Parse { get; set; } = new();

    [Description("fbmdr: its own config schema, passed through, plus attributes: the parsed attributes to report, one text column each. fbmcp-w sets input.")]
    public JsonObject Report { get; set; } = [];

    [Description("How fbmp records become fbmdr NDJSON lines.")]
    public BridgeConfig Bridge { get; set; } = new();

    [Description("How the terminal of each archive is found. Reported on every row.")]
    public TerminalConfig Terminal { get; set; } = new();

    [Description("The aggregation of the matched rows, reported apart from them.")]
    public SummaryConfig Summary { get; set; } = new();

    [Description("Workflow-defined categories of findings: a value derived per row is counted per UTC day and reported apart from the rows.")]
    public CategoriesConfig Categories { get; set; } = new();

    [Description("Business rules: counts, durations and sequences of step lines, found next to parse.filter.")]
    public RulesConfig? Rules { get; set; }

    [Description("What the rows are and what each field is for, so the portal shows charts that fit. Null: events.")]
    public DatasetConfig? Dataset { get; set; }

    [Description("Unified row-level derivations evaluated during ingestion: filename/path/sheet captures, lookups, regex rules, numeric bucketing, or arithmetic expressions.")]
    public IReadOnlyList<DeriveConfig>? Derive { get; set; }

    public WorkflowAuditConfig Audit { get; set; } = new();
}

public sealed record ExtractConfig
{
    public ExtractContextConfig Context { get; set; } = new();

    [Description("zip, cab or a nested kind for archives; file when each input is the file to parse; xlsx for Excel workbooks.")]
    public ArchiveKind Kind { get; set; } = ArchiveKind.Zip;

    [Description("kind xlsx: globs on the sheet names to read. Empty: every sheet.")]
    public IReadOnlyList<string> Sheets { get; set; } = [];

    [Description("Instead of kind: the inputs' format name (\"zip\", \"cab\").")]
    public string? Format { get; set; }

    [Description("Instead of kind: the inner archives' format name, for nested archives.")]
    public string? InnerFormat { get; set; }

    [Description("The folder in the archive to look in. Null or \"\" is the root.")]
    public string? Folder { get; set; }

    public MatchConfig Match { get; set; } = new();

    public NestedConfig Nested { get; set; } = new();

    public ExtractStrategy Strategy { get; set; } = ExtractStrategy.Auto;

    public CallbackConfig Callback { get; set; } = new();

    [Description("Settings for the folder strategy. Files go to a temporary run folder that is deleted afterwards.")]
    public FolderOutputConfig FolderOutput { get; set; } = new();

    public IoMode IoMode { get; set; } = IoMode.Auto;

    public HintsConfig Hints { get; set; } = new();

    [Description("kind file or xlsx: number of leading rows to skip before parsing (0-1000).")]
    public int SkipRows { get; set; }
}

/// <summary>fbme context settings. Zero means the fbme default.</summary>
public sealed record ExtractContextConfig
{
    public int Threads { get; set; }
    public int MaxOpenArchives { get; set; }
    public int MaxActiveArchives { get; set; }
    public int MaxInnerArchives { get; set; }

    [Description("0 means memoryBudgetPercent of RAM, at most maxMemoryBudgetMb. A whole file (callback.chunked false) may be at most this divided by threads.")]
    public ulong MemoryBudgetMb { get; set; }

    [Description("Used when memoryBudgetMb is 0: the share of RAM for the budget, 1-100. 0 means 75.")]
    public int MemoryBudgetPercent { get; set; }

    [Description("Used when memoryBudgetMb is 0: the upper bound of the budget. 0 means 16 GB.")]
    public ulong MaxMemoryBudgetMb { get; set; }

    [Description("1-100; 0 means no limit.")]
    public int MaxCpuPercent { get; set; }
}

public sealed record MatchConfig
{
    [Description("File extensions, for example \".log\".")]
    public IReadOnlyList<string> Extensions { get; set; } = [];

    [Description("Globs on the file name.")]
    public IReadOnlyList<string> Globs { get; set; } = [];

    [Description("Globs on the path below folder.")]
    public IReadOnlyList<string> PathGlobs { get; set; } = [];

    [Description("Include sub-folders.")]
    public bool Recursive { get; set; }

    public bool CaseSensitive { get; set; }
}

public sealed record NestedConfig
{
    public InnerDetect InnerDetect { get; set; } = InnerDetect.Extension;

    [Description("The folder of the outer archive to look for inner archives in. Null is anywhere.")]
    public string? InnerFolder { get; set; }

    public InnerZipMode InnerZipMode { get; set; } = InnerZipMode.Stream;
}

public sealed record CallbackConfig
{
    [Description("One thread, in archive order.")]
    public bool Serial { get; set; }

    [Description("Hand files over in pieces of chunkSizeKb (default). false: whole files, at most fbme's memory budget divided by its threads each.")]
    public bool Chunked { get; set; } = true;

    [Description("0 means 1024 (1 MB).")]
    public ulong ChunkSizeKb { get; set; }

    [Description("Skip CRC checks: in fbme (callback, folder) and in fbmp for files read in place. Stored files are then read zero-copy.")]
    public bool SkipCrcCheck { get; set; }
}

public sealed record FolderOutputConfig
{
    public FolderLayout Layout { get; set; } = FolderLayout.PerArchive;
    public OverwriteMode Overwrite { get; set; } = OverwriteMode.Replace;
    public bool SkipTimestamps { get; set; }
    public bool SkipAttributes { get; set; }

    [Description("Flush each file to the disk.")]
    public bool Durable { get; set; }
}

/// <summary>Size hints that help fbme plan its work. Zero means unknown.</summary>
public sealed record HintsConfig
{
    public ulong ArchiveCount { get; set; }
    public ulong TotalBytes { get; set; }
    public ulong ExpectedEntries { get; set; }
}

public sealed record ParseConfig
{
    public ParseContextConfig Context { get; set; } = new();

    [Description("lines, pattern, jsonl, syslog, logfmt, csv, xml, or a plugin's parser name.")]
    public string Parser { get; set; } = "lines";

    [Description("The parser's settings. Values may be strings, numbers, booleans or lists of strings.")]
    [JsonConverter(typeof(ParserSettingsConverter))]
    public Dictionary<string, string> Settings { get; set; } = [];

    public ParseOptionsConfig Options { get; set; } = new();

    [Description("How the files write decimals: \".\" (1,234.50) or \",\" (1.234,50 or 1 234,50). Stored text is not changed.")]
    [JsonPropertyName("decimal")]
    public string DecimalMark { get; set; } = ".";

    /// <summary>True when numbers are written with a decimal comma.</summary>
    public bool DecimalComma() => DecimalMark == ",";

    [Description("Which records to keep. Null keeps all.")]
    public FilterNode? Filter { get; set; }

    [Description("fbmp parser plugin files or folders. Relative to the workflow file.")]
    public IReadOnlyList<string> Plugins { get; set; } = [];
}

/// <summary>fbmp context settings. Zero means the fbmp default.</summary>
public sealed record ParseContextConfig
{
    [Description("0 means the number of performance cores.")]
    public int Threads { get; set; }

    [Description("0 means memoryBudgetPercent of RAM, at most maxMemoryBudgetMb.")]
    public ulong MemoryBudgetMb { get; set; }

    [Description("Used when memoryBudgetMb is 0: the share of RAM for the budget, 1-100. 0 means 75.")]
    public int MemoryBudgetPercent { get; set; }

    [Description("Used when memoryBudgetMb is 0: the upper bound of the budget. 0 means 16 GB.")]
    public ulong MaxMemoryBudgetMb { get; set; }

    [Description("1-100; 0 means 100.")]
    public int MaxCpuPercent { get; set; }
}

public sealed record ParseOptionsConfig
{
    public bool CopyStrings { get; set; }
    public bool LineNumbers { get; set; } = true;
    public bool Multiline { get; set; } = true;
    public bool KeepMalformed { get; set; }
    public bool AssumeSorted { get; set; }

    [Description("Year for timestamps without one. 0 means the current year.")]
    public int DefaultYear { get; set; }

    [Description("0 means no limit.")]
    public ulong MaxRecords { get; set; }

    public TextEncoding Encoding { get; set; } = TextEncoding.Auto;
}

public sealed record BridgeConfig
{
    public DuplicateAttributes DuplicateAttributes { get; set; } = DuplicateAttributes.First;
}

public sealed record TerminalConfig
{
    [Description("none, machineName (this computer), archiveName (regex on the archive's file name), archiveFile (regex on a file inside an archive).")]
    public TerminalSource Source { get; set; } = TerminalSource.None;

    [Description("archiveName and archiveFile: the regex. The terminal is its group 'terminal', or group 1.")]
    public string? Pattern { get; set; }

    [Description("archiveFile: the file inside the archive. With '/' it is a path glob below the root; without, a file name glob matched in every folder.")]
    public string? File { get; set; }

    [Description("archiveFile: the archive that holds the file, when it is not the log archive itself.")]
    public TerminalArchiveConfig? Archive { get; set; }

    [Description("archiveFile: the holding archive's kind. Null uses extract.kind with its nested settings.")]
    public ArchiveKind? Kind { get; set; }

    public TerminalFileEncoding Encoding { get; set; } = TerminalFileEncoding.Auto;

    [Description("archiveFile: files larger than this count as missing.")]
    public int MaxFileKb { get; set; } = 1024;

    public TerminalMissingConfig OnMissing { get; set; } = new();
}

public sealed record TerminalArchiveConfig
{
    [Description("A regex on the log archive's file name. Its named groups fill the {placeholders} of name.")]
    public string Match { get; set; } = "";

    [Description("The holding archive's file name, in the log archive's folder, for example \"{set}_CONFIG FOLDER.cab\".")]
    public string Name { get; set; } = "";
}

public sealed record TerminalMissingConfig
{
    public TerminalMissingAction Action { get; set; } = TerminalMissingAction.Fail;

    [Description("The terminal reported with action 'value'.")]
    public string? Value { get; set; }
}

public sealed record SummaryConfig
{
    [Description("The group columns: terminal, archive, file, day, or attrs.<key> for a parsed attribute. Default: terminal, day.")]
    public IReadOnlyList<string> GroupBy { get; set; } = ["terminal", "day"];

    [Description("fbmdr reporters for the summary rows, in fbmdr's own schema. Empty: the summary is only in the run result.")]
    public JsonArray Reporters { get; set; } = [];
}

/// <summary>
/// The shape of a workflow's data (docs/features/datasets.md). fbmcp-w checks it; fbmcp-c and the portal read it.
/// Null when the workflow has none, so its hash stays as before.
/// </summary>
public sealed record DatasetConfig
{
    [Description("events (something happened at a time; the default), records (one thing as it is, no time axis) or measurements (a value measured at a time or for a period).")]
    public DatasetShape Shape { get; set; } = DatasetShape.Events;

    [Description("true: fbmcp-c stores a row only once. A row read again unchanged is not added, and with key, only the latest version of each key counts; older versions are kept for as-of reads. fbmcp-c then computes the summaries, categories and measures itself. Needs a report reporter to fbmcp-c's /ingest/rows.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Dedupe { get; set; }

    [Description("What identifies one thing: a field (for example a student id, with role id), or a list of fields that together identify it (for example [\"@source\", \"property_id\", \"@time\"]). @source is the row's terminal and @time its time. With dedupe, a newer row of the same key replaces the older one.")]
    [JsonConverter(typeof(DatasetKeyConverter))]
    public List<string>? Key { get; set; }

    [Description("Report or derived attributes and their role (shorthand string or object with role, label, unit, format, defaultAgg, polarity). Personal fields are masked by fbmcp-c and may not be counted.")]
    [JsonConverter(typeof(DatasetFieldsConverter))]
    public Dictionary<string, DatasetFieldConfig> Fields { get; set; } = [];

    [Description("Optional logical group name (1-64 characters).")]
    public string? Group { get; set; }

    [Description("How the portal names the source of each row (the terminal column).")]
    public DatasetSourceConfig? Source { get; set; }

    [Description("What the portal calls one row and many rows, for example grade and grades. Without it the portal says event and events.")]
    public DatasetLabelsConfig? Labels { get; set; }

    [Description("Who or what the rows are about, for example a student. Workflows with the same subject field are linked: the portal shows one subject across all of them.")]
    public DatasetSubjectConfig? Subject { get; set; }

    [Description("The charts the portal shows for this workflow: tile specs in fbmcp-c's dashboard format, without workflow and range (a view follows the portal's range). fbmcp-c checks them when the config is stored; fbmcp-w only keeps them. At most 20.")]
    public JsonArray Views { get; set; } = [];

    [Description("The order of a dimension's values, lowest first, for example mother_education: [none, primary, secondary, higher]. The portal lists those values in that order instead of by size. A field that is not here keeps the value order of the data (numbers in names such as \"2-5 h\" are ordered by the portal). Each field must have role dimension; at most 64 values per field.")]
    public Dictionary<string, List<string>> Order { get; set; } = [];

    [Description("Dedicated dashboard preset and semantic slot bindings configured at data ingestion setup (monitoring, schools, hotels, financial, real-estate).")]
    public DatasetDashboardConfig? Dashboard { get; set; }
}

public sealed record DatasetDashboardConfig
{
    [Description("The dedicated dashboard preset for this workspace: monitoring, schools, hotels, financial, or real-estate.")]
    public DashboardPreset Preset { get; set; } = DashboardPreset.Monitoring;

    [Description("Semantic role of this workflow inside its workspace, e.g. errors, crashes, directory, assessments, pnl, operations, transactions, ohlcv. 1-32 characters.")]
    public string? Role { get; set; }

    [Description("Optional display title for the workspace. Defaults to dataset.group or workflow id. 1-64 characters.")]
    public string? Title { get; set; }

    [Description("Default time window when opening the dashboard, e.g. 24h, 7d, 30d, 90d, 12m, or all.")]
    public string? DefaultRange { get; set; }

    [Description("Visual severity tier for monitoring workflows (critical, high, medium, low, info).")]
    public DashboardSeverity? Severity { get; set; }

    [Description("Currency code or unit for company/financial dashboards, e.g. EUR, USD, USDT. 1-12 characters.")]
    public string? Currency { get; set; }

    [Description("Preset-specific semantic column bindings mapping dataset fields into dashboard widgets.")]
    public JsonObject? Slots { get; set; }
}

public sealed record DatasetSubjectConfig
{
    [Description("The report attribute that names the subject, for example student_id. Its role must be id or dimension, never personal. It must hold the same values in every linked workflow.")]
    public string Field { get; set; } = "";

    [Description("What one subject is called, for example Student. 1-32 characters.")]
    public string Label { get; set; } = "";
}

public sealed record DatasetLabelsConfig
{
    [Description("One row, for example grade. 1-32 characters.")]
    public string One { get; set; } = "";

    [Description("Many rows, for example grades. 1-32 characters.")]
    public string Many { get; set; } = "";
}

public sealed record DatasetSourceConfig
{
    [Description("The name shown instead of \"Terminal\", for example School. 1-32 characters.")]
    public string Label { get; set; } = "";
}

public sealed record WorkflowAuditConfig
{
    [Description("Also compute SHA-256 of files read in place (locations strategy). Reads them twice.")]
    public bool HashFiles { get; set; }
}

public sealed record CategoriesConfig
{
    [Description("The categories to count. Each row's value of the chosen attribute (or a regex on it) is counted per UTC day.")]
    public IReadOnlyList<CategoryConfig> Entries { get; set; } = [];

    [Description("fbmdr reporters for the category rows, in fbmdr's own schema. Empty: the categories are only in the run result.")]
    public JsonArray Reporters { get; set; } = [];
}

public sealed record CategoryConfig
{
    [Description("The category's name. It is also the row attribute that holds the derived value.")]
    public string Name { get; set; } = "";

    [Description("The parsed attribute to derive the value from.")]
    public string Attr { get; set; } = "";

    [Description("A regex on the attribute's value. The value is group 'value', or group 1. Empty: the attribute as it is.")]
    public string? Regex { get; set; }

    [Description("Labels for the value: the first rule whose regex matches the attribute (or the regex capture) gives the value.")]
    public IReadOnlyList<CategoryRuleConfig>? Rules { get; set; }

    [Description("The value when the attribute is missing or no regex or rule matches. Empty: such a row is not counted.")]
    public string? Fallback { get; set; }

    [Description("The most characters kept of a value. 0 means 128; at most 512.")]
    public int MaxLength { get; set; }
}

public sealed record CategoryRuleConfig
{
    [Description("The category value of a matching row.")]
    public string Value { get; set; } = "";

    [Description("The regex that selects the rows with this value.")]
    public string Regex { get; set; } = "";
}

public sealed record DatasetFieldConfig
{
    public FieldRole Role { get; set; }
    public string? Label { get; set; }
    public string? Unit { get; set; }
    public FieldFormat? Format { get; set; }
    public FieldAgg? DefaultAgg { get; set; }
    public FieldPolarity? Polarity { get; set; }

    [JsonIgnore]
    public bool IsShorthand =>
        Label is null && Unit is null && Format is null && DefaultAgg is null && Polarity is null;

    public static implicit operator DatasetFieldConfig(FieldRole role) => new() { Role = role };
}

public sealed record DeriveConfig
{
    [Description("Derived attribute name.")]
    public string Name { get; set; } = "";

    [Description("Source parsed or earlier derived attribute name.")]
    public string? FromAttr { get; set; }

    [Description("Regex with (?<value>...) or capture group 1 applied to the file name.")]
    public string? FromFile { get; set; }

    [Description("Regex with (?<value>...) or capture group 1 applied to the outer archive file name.")]
    public string? FromArchive { get; set; }

    [Description("Regex with (?<value>...) or capture group 1 applied to the inner path inside the archive.")]
    public string? FromPath { get; set; }

    [Description("Regex with (?<value>...) or capture group 1 applied to the XLSX sheet name.")]
    public string? FromSheet { get; set; }

    [Description("Optional regex capture (?<value>...) or group 1 applied after reading the source value.")]
    public string? Regex { get; set; }

    [Description("Exact lookup map replacing matched keys with display values.")]
    public Dictionary<string, string>? Map { get; set; }

    [Description("Ordered regex classification rules (first match wins).")]
    public IReadOnlyList<CategoryRuleConfig>? Rules { get; set; }

    [Description("Numeric range buckets [min, max) assigning a band label.")]
    public IReadOnlyList<DeriveBucketConfig>? Buckets { get; set; }

    [Description("Safe arithmetic expression over numeric attributes, e.g. \"(close - open) / open * 100\".")]
    public string? Expr { get; set; }

    [Description("Whole-day difference between two date attributes (to - from), e.g. nights or lead_time. Dates are read by parse.settings.date_order. For a csv column that is also the row's time, name it twice in parse.settings.columns: ts=Arrival,arrival_date=Arrival.")]
    public DeriveDateDiffConfig? DateDiffDays { get; set; }

    [Description("Fallback value when missing or unmatched. Empty drops the derived value.")]
    public string? Fallback { get; set; }

    [Description("Maximum length kept (0 means 128; at most 512).")]
    public int MaxLength { get; set; }
}

public sealed record DeriveBucketConfig
{
    [Description("Inclusive lower bound.")]
    public double? Min { get; set; }

    [Description("Exclusive upper bound.")]
    public double? Max { get; set; }

    [Description("Label assigned to numbers in this bucket.")]
    public string Label { get; set; } = "";
}

public sealed record DeriveDateDiffConfig
{
    [Description("Start date attribute name (e.g. arrival_date or booking_date).")]
    public string From { get; set; } = "";

    [Description("End date attribute name (e.g. departure_date or arrival_date).")]
    public string To { get; set; } = "";
}

/// <summary>
/// An API, a database or a plug as the workflow's input (docs/features/sources.md). parse.filter and rules still apply;
/// extract and terminal are not used, and parse.parser only by a plug, whose CSV files fbmp parses.
/// </summary>
public sealed record SourceConfig
{
    [Description("api (fbma reads a JSON API), db (fbmq reads a database) or plug (a program of runtime.plugs fetches the data).")]
    public SourceKind Kind { get; set; } = SourceKind.Api;

    [Description("The terminal reported on every row, for example the API's or the database's name. 1-128 characters.")]
    public string Terminal { get; set; } = "";

    [Description("kind api: the API to read.")]
    public ApiSourceConfig? Api { get; set; }

    [Description("kind db: the database to read.")]
    public DbSourceConfig? Db { get; set; }

    [Description("kind plug: the program that fetches the data, and its settings (docs/features/plugs.md).")]
    public PlugSourceConfig? Plug { get; set; }

    [Description("How often fbmcp serve and the agent read the source. Null: only when run by hand or by the portal.")]
    public SourceScheduleConfig? Schedule { get; set; }
}

public sealed record PlugSourceConfig
{
    [Description("The plug's name in runtime.plugs of the instance config.")]
    public string Name { get; set; } = "";

    [Description("The plug's own settings, as text. In remote mode a value that is a secret must be ${env:NAME}.")]
    public Dictionary<string, string> Settings { get; set; } = [];
}

public sealed record SourceScheduleConfig
{
    [Description("Seconds between reads, at least 60. Not together with dayOfMonth.")]
    public int? IntervalSec { get; set; }

    [Description("Read once a month, from this day at 00:00 UTC, 1-28. Sources with the same day are read together. Not together with intervalSec.")]
    public int? DayOfMonth { get; set; }

    /// <summary>When a source that was last read at <paramref name="read"/> is due again.</summary>
    public DateTimeOffset DueAfter(DateTimeOffset read)
    {
        if (DayOfMonth is not { } day) return read + TimeSpan.FromSeconds(Math.Max(60, IntervalSec ?? 0));
        DateTimeOffset utc = read.ToUniversalTime();
        var due = new DateTimeOffset(utc.Year, utc.Month, Math.Clamp(day, 1, 28), 0, 0, 0, TimeSpan.Zero);
        return due > utc ? due : due.AddMonths(1);
    }
}

public sealed record ApiSourceConfig
{
    [Description("The first page's URL (https; http only for hosts in the instance's runtime.allowedHttpApiHosts). Put secrets in headers, not in the URL.")]
    public string Url { get; set; } = "";

    [Description("Query parameters added to every request.")]
    public Dictionary<string, string> Query { get; set; } = [];

    [Description("Headers sent with every request, for example Authorization. In remote mode a header value that is a secret must be ${env:NAME}.")]
    public Dictionary<string, string> Headers { get; set; } = [];

    [Description("json (one JSON document per page) or ndjson (one record per line).")]
    public ApiFormat Format { get; set; } = ApiFormat.Json;

    [Description("format json: a JSON pointer to the array of records, for example /data. Null: the body is the array.")]
    public string? Records { get; set; }

    public ApiPagingConfig Paging { get; set; } = new();

    [Description("The attributes to read: name to JSON pointer, for example {\"customer\": \"/customer/id\"}. Empty: every top-level field.")]
    public Dictionary<string, string> Fields { get; set; } = [];

    [Description("The field with the record's time. Null: records have no time.")]
    public string? TimeField { get; set; }

    [Description("For a time stored as a number.")]
    public SourceTimeUnit TimeUnit { get; set; } = SourceTimeUnit.Seconds;

    [Description("For times written without a zone: minutes east of UTC.")]
    public int TimeOffsetMinutes { get; set; }

    [Description("A field that only grows (a time or a number). Each read then starts after the last one. Needs idField.")]
    public string? CursorField { get; set; }

    [Description("The field that identifies a record, so records at the last cursor value are not read twice.")]
    public string? IdField { get; set; }

    [Description("A query parameter that sends the cursor value to the API, so it filters on its side.")]
    public string? CursorParam { get; set; }

    [Description("A PEM file of certificate authorities to trust instead of the system's.")]
    public string? CaFile { get; set; }

    public ApiLimitsConfig Limits { get; set; } = new();
}

public sealed record ApiPagingConfig
{
    [Description("none, pageNumber, offset, nextToken, nextUrl or linkHeader.")]
    public ApiPagingKind Kind { get; set; } = ApiPagingKind.None;

    [Description("pageNumber, offset, nextToken: the query parameter that carries the page, offset or token.")]
    public string? Param { get; set; }

    [Description("pageNumber: the first page's number. Default 1.")]
    public long First { get; set; } = 1;

    [Description("The query parameter that carries the page size.")]
    public string? SizeParam { get; set; }

    [Description("The page size. pageNumber and offset need it to know the last page; 0: a short page is not detected, an empty page ends.")]
    public long Size { get; set; }

    [Description("nextToken and nextUrl: a JSON pointer to the next token or URL in the body.")]
    public string? TokenPointer { get; set; }
}

/// <summary>fbma's limits. Zero means fbma's default.</summary>
public sealed record ApiLimitsConfig
{
    public uint MaxPages { get; set; }
    public uint MaxPageMb { get; set; }
    public ulong MaxRecords { get; set; }
    public uint ConnectTimeoutMs { get; set; }
    public uint RequestTimeoutMs { get; set; }
    public uint MaxTries { get; set; }
    public uint MaxRetryWaitMs { get; set; }
}

public sealed record DbSourceConfig
{
    [Description("duckdb, mysql (MySQL and MariaDB), postgres, sqlite or sqlserver.")]
    public string Driver { get; set; } = "";

    [Description("postgres: a libpq connection string that names its host (\"host=db dbname=shop user=reader password=${env:SHOP_DB_PASSWORD}\"). mysql: \"host=db port=3306 user=reader password=${env:SHOP_DB_PASSWORD} database=shop\". sqlserver: ODBC settings without a driver (\"Server=db,1433;Database=shop;UID=reader;PWD=${env:SHOP_DB_PASSWORD}\"). sqlite and duckdb: the database file. In remote mode a password must be ${env:NAME}. Use a read-only database user; for sqlserver it is required, as fbmq cannot keep a SQL Server query from writing.")]
    public string Connection { get; set; } = "";

    [Description("A table to read (schema.table). Exactly one of table and query.")]
    public string? Table { get; set; }

    [Description("With table: the columns to read. Empty: every column.")]
    public IReadOnlyList<string> Columns { get; set; } = [];

    [Description("One read-only SELECT statement. Exactly one of table and query.")]
    public string? Query { get; set; }

    public string? TimeColumn { get; set; }

    public SourceTimeUnit TimeUnit { get; set; } = SourceTimeUnit.Seconds;

    public int TimeOffsetMinutes { get; set; }

    [Description("A column that only grows, such as an id. Each read then starts after the last value read.")]
    public string? CursorColumn { get; set; }

    [Description("The most rows one read takes. 0: no limit. With a cursor column the next read goes on from there.")]
    public ulong MaxRows { get; set; }
}
