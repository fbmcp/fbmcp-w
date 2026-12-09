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
    [JsonPropertyName("$schema")]
    [Description("Optional link to the JSON Schema, for editors. Ignored by fbmcp-w.")]
    public string? Schema { get; set; }

    [Description("The config format version. Must be 1, 2 (adds categories), 3 (adds rules) or 4 (adds the dataset).")]
    public int SchemaVersion { get; set; } = 1;

    [Description("The workflow id. Must match the file name.")]
    public string Id { get; set; } = "";

    [Description("Set by fbmcp-w when it writes the file. The history is authoritative. Not part of the hash.")]
    public long Revision { get; set; }

    public string? Description { get; set; }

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

    [Description("Business rules: counts, durations and sequences of step lines, found next to parse.filter. Requires schemaVersion 3.")]
    public RulesConfig? Rules { get; set; }

    [Description("What the rows are and what each field is for, so the portal shows charts that fit. Null: events. Requires schemaVersion 4.")]
    public DatasetConfig? Dataset { get; set; }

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

    [Description("lines, pattern, jsonl, syslog, logfmt, csv, or a plugin's parser name.")]
    public string Parser { get; set; } = "lines";

    [Description("The parser's settings. Values may be strings, numbers, booleans or lists of strings.")]
    [JsonConverter(typeof(ParserSettingsConverter))]
    public Dictionary<string, string> Settings { get; set; } = [];

    public ParseOptionsConfig Options { get; set; } = new();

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

    [Description("append (every run adds its rows; the default) or snapshot (every successful run is the whole dataset and replaces the workflow's earlier runs in fbmcp-c). snapshot needs a report reporter to fbmcp-c's /ingest/rows.")]
    public DatasetMode Mode { get; set; } = DatasetMode.Append;

    [Description("The field that identifies one thing, for example a student id. It must be a report attribute with role id.")]
    public string? Key { get; set; }

    [Description("Report attributes and their role: id, dimension, measure, time, text or personal. Personal fields are masked by fbmcp-c and may not be counted.")]
    public Dictionary<string, FieldRole> Fields { get; set; } = [];

    [Description("How the portal names the source of each row (the terminal column).")]
    public DatasetSourceConfig? Source { get; set; }

    [Description("What the portal calls one row and many rows, for example grade and grades. Without it the portal says event and events.")]
    public DatasetLabelsConfig? Labels { get; set; }

    [Description("Who or what the rows are about, for example a student. Workflows with the same subject field are linked: the portal shows one subject across all of them.")]
    public DatasetSubjectConfig? Subject { get; set; }

    [Description("The charts the portal shows for this workflow: tile specs in fbmcp-c's dashboard format, without workflow and range (a view follows the portal's range). fbmcp-c checks them when the config is stored; fbmcp-w only keeps them. At most 20.")]
    public JsonArray Views { get; set; } = [];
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
