// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Config.Native;

/// <summary>
/// How each native setting is reached (docs/features/native-interop.md): either a config key,
/// or the reason fbmcp-w sets it itself. Tests check that every field the ABI probe lists
/// is here and that every config key exists in the model.
/// </summary>
public static class NativeParity
{
    /// <summary>A config key path, or (for values fbmcp-w sets itself) the reason.</summary>
    public sealed record Entry(string? ConfigPath, string? SetBy = null)
    {
        public static Entry Config(string path) => new(path);

        public static Entry Internal(string reason) => new(null, reason);
    }

    private const string Binding = "the binding (struct size)";

    /// <summary>C struct name → C field name → how it is set.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, Entry>> Structs { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, Entry>>(StringComparer.Ordinal)
        {
            ["fbme_context_options"] = new Dictionary<string, Entry>(StringComparer.Ordinal)
            {
                ["size"] = Entry.Internal(Binding),
                ["threads"] = Entry.Config("extract.context.threads"),
                ["max_open_archives"] = Entry.Config("extract.context.maxOpenArchives"),
                ["max_active_archives"] = Entry.Config("extract.context.maxActiveArchives"),
                ["max_inner_archives"] = Entry.Config("extract.context.maxInnerArchives"),
                ["memory_budget"] = Entry.Config("extract.context.memoryBudgetMb"),
                ["max_cpu_percent"] = Entry.Config("extract.context.maxCpuPercent"),
                ["memory_budget_percent"] = Entry.Config("extract.context.memoryBudgetPercent"),
                ["max_memory_budget"] = Entry.Config("extract.context.maxMemoryBudgetMb"),
                ["license_path"] = Entry.Internal("instance license config (fbmcp.json: license.*)"),
                ["license_text"] = Entry.Internal("instance license config / environment"),
            },
            ["fbme_request"] = new Dictionary<string, Entry>(StringComparer.Ordinal)
            {
                ["size"] = Entry.Internal(Binding),
                ["archives"] = Entry.Internal("the run's inputs"),
                ["archive_count"] = Entry.Internal("the run's inputs"),
                ["hint_archive_count"] = Entry.Config("extract.hints.archiveCount"),
                ["hint_total_bytes"] = Entry.Config("extract.hints.totalBytes"),
                ["hint_expected_entries"] = Entry.Config("extract.hints.expectedEntries"),
                ["kind"] = Entry.Config("extract.kind"),
                ["folder"] = Entry.Config("extract.folder"),
                ["extensions"] = Entry.Config("extract.match.extensions"),
                ["extension_count"] = Entry.Config("extract.match.extensions"),
                ["globs"] = Entry.Config("extract.match.globs"),
                ["glob_count"] = Entry.Config("extract.match.globs"),
                ["path_globs"] = Entry.Config("extract.match.pathGlobs"),
                ["path_glob_count"] = Entry.Config("extract.match.pathGlobs"),
                ["recursive"] = Entry.Config("extract.match.recursive"),
                ["case_sensitive"] = Entry.Config("extract.match.caseSensitive"),
                ["output"] = Entry.Config("extract.strategy"),
                ["callback"] = Entry.Internal("the pipeline's bridge to fbmp"),
                ["callback_user"] = Entry.Internal("the pipeline's bridge to fbmp"),
                ["callback_serial"] = Entry.Config("extract.callback.serial"),
                ["callback_whole_file"] = Entry.Config("extract.callback.chunked"),
                ["chunk_size"] = Entry.Config("extract.callback.chunkSizeKb"),
                ["skip_crc_check"] = Entry.Config("extract.callback.skipCrcCheck"),
                ["io_mode"] = Entry.Config("extract.ioMode"),
                ["cancel"] = Entry.Internal("the run's cancellation"),
                ["output_dir"] = Entry.Internal("a temporary folder per run, deleted afterwards"),
                ["folder_layout"] = Entry.Config("extract.folderOutput.layout"),
                ["overwrite"] = Entry.Config("extract.folderOutput.overwrite"),
                ["skip_timestamps"] = Entry.Config("extract.folderOutput.skipTimestamps"),
                ["skip_attributes"] = Entry.Config("extract.folderOutput.skipAttributes"),
                ["durable"] = Entry.Config("extract.folderOutput.durable"),
                ["inner_detect"] = Entry.Config("extract.nested.innerDetect"),
                ["inner_folder"] = Entry.Config("extract.nested.innerFolder"),
                ["inner_zip_mode"] = Entry.Config("extract.nested.innerZipMode"),
                ["format"] = Entry.Config("extract.format"),
                ["inner_format"] = Entry.Config("extract.innerFormat"),
            },
            ["fbmp_context_options"] = new Dictionary<string, Entry>(StringComparer.Ordinal)
            {
                ["threads"] = Entry.Config("parse.context.threads"),
                ["memory_budget"] = Entry.Config("parse.context.memoryBudgetMb"),
                ["max_cpu_percent"] = Entry.Config("parse.context.maxCpuPercent"),
                ["memory_budget_percent"] = Entry.Config("parse.context.memoryBudgetPercent"),
                ["max_memory_budget"] = Entry.Config("parse.context.maxMemoryBudgetMb"),
                ["license_path"] = Entry.Internal("instance license config (fbmcp.json: license.*)"),
                ["license_text"] = Entry.Internal("instance license config / environment"),
            },
            ["fbmp_options"] = new Dictionary<string, Entry>(StringComparer.Ordinal)
            {
                ["copy_strings"] = Entry.Config("parse.options.copyStrings"),
                ["line_numbers"] = Entry.Config("parse.options.lineNumbers"),
                ["multiline"] = Entry.Config("parse.options.multiline"),
                ["keep_malformed"] = Entry.Config("parse.options.keepMalformed"),
                ["assume_sorted"] = Entry.Config("parse.options.assumeSorted"),
                ["default_year"] = Entry.Config("parse.options.defaultYear"),
                ["max_records"] = Entry.Config("parse.options.maxRecords"),
                ["encoding"] = Entry.Config("parse.options.encoding"),
            },
        };

    /// <summary>Native settings passed as function arguments rather than struct fields.</summary>
    public static IReadOnlyDictionary<string, Entry> Functions { get; } = new Dictionary<string, Entry>(StringComparer.Ordinal)
    {
        ["fbmp_session_create.parser_name"] = Entry.Config("parse.parser"),
        ["fbmp_session_create.config"] = Entry.Config("parse.settings"),
        ["fbmp_session_create.filter"] = Entry.Config("parse.filter"),
        ["fbmp_plugin_load"] = Entry.Config("parse.plugins"),
        ["fbmp_plugin_load_dir"] = Entry.Config("parse.plugins"),
        ["fbmp_filter_all"] = Entry.Config("parse.filter.all"),
        ["fbmp_filter_none"] = Entry.Config("parse.filter.none"),
        ["fbmp_filter_time_range"] = Entry.Config("parse.filter.timeRange"),
        ["fbmp_filter_text"] = Entry.Config("parse.filter.contains"),
        ["fbmp_filter_attribute"] = Entry.Config("parse.filter.attribute"),
        ["fbmp_filter_regex"] = Entry.Config("parse.filter.regex"),
        ["fbmp_filter_and"] = Entry.Config("parse.filter.and"),
        ["fbmp_filter_or"] = Entry.Config("parse.filter.or"),
        ["fbmp_filter_not"] = Entry.Config("parse.filter.not"),
        ["fbmdr_ctx_create_from_config"] = Entry.Config("report"),
    };
}
