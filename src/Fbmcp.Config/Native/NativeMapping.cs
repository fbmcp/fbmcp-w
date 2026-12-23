// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Config.Model;
using Fbmcp.Native;
using Fbme;
using Fbmp;

namespace Fbmcp.Config.Native;

/// <summary>
/// Turns config sections into the native libraries' settings. This is the one place where
/// config keys meet native fields; the parity tests check that every native field is reached.
/// Pass resolved configs (with <c>${env:}</c> replaced).
/// </summary>
public static partial class NativeMapping
{
    private const ulong Mb = 1024 * 1024;

    public static NativeLibraryPaths ToNativePaths(NativePathsConfig native, Func<string, string> resolvePath)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(resolvePath);
        return new NativeLibraryPaths(
            native.Fbme is null ? null : resolvePath(native.Fbme),
            native.Fbmp is null ? null : resolvePath(native.Fbmp),
            native.Fbmdr is null ? null : resolvePath(native.Fbmdr),
            native.CheckVersions,
            native.Fbma is null ? null : resolvePath(native.Fbma),
            native.Fbmq is null ? null : resolvePath(native.Fbmq));
    }

    public static FbmeContextOptions ToFbmeContextOptions(ExtractContextConfig c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new FbmeContextOptions
        {
            Threads = c.Threads,
            MaxOpenArchives = c.MaxOpenArchives,
            MaxActiveArchives = c.MaxActiveArchives,
            MaxInnerArchives = c.MaxInnerArchives,
            MemoryBudget = checked(c.MemoryBudgetMb * Mb),
            MaxCpuPercent = c.MaxCpuPercent,
            MemoryBudgetPercent = c.MemoryBudgetPercent,
            MaxMemoryBudget = checked(c.MaxMemoryBudgetMb * Mb),
        };
    }

    /// <summary>
    /// The fbme output mode for a fixed strategy. <c>auto</c> has no single mode: the pipeline
    /// starts with locations and hands the files fbmp cannot read in place to callback mode.
    /// </summary>
    public static FbmeOutputMode ToFbmeOutput(ExtractStrategy strategy) => strategy switch
    {
        ExtractStrategy.Locations => FbmeOutputMode.Locations,
        ExtractStrategy.Callback => FbmeOutputMode.Callback,
        ExtractStrategy.Folder => FbmeOutputMode.Folder,
        _ => throw new ArgumentException("auto picks the output mode per file; pass a fixed mode.", nameof(strategy)),
    };

    /// <summary>
    /// The parser settings a session gets. For kind xlsx fbmcp-w writes each sheet as CSV itself
    /// (comma, double quotes, the first row as header, newlines kept inside quotes), so those
    /// settings are fixed; the validator refuses them in the config.
    /// </summary>
    public static Dictionary<string, string> ParserSettings(ExtractConfig e, ParseConfig p)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(p);
        if (e.Kind != ArchiveKind.Xlsx)
        {
            return p.Settings;
        }
        return new Dictionary<string, string>(p.Settings, StringComparer.Ordinal)
        {
            ["delimiter"] = ",",
            ["quote"] = "\"",
            ["header"] = "true",
            ["quoted_newlines"] = "true",
        };
    }

    /// <summary>
    /// The fbme request for one run. Archives, the output mode and the output folder come from
    /// the run; everything else from the config.
    /// </summary>
    public static FbmeRequest ToFbmeRequest(
        ExtractConfig e, IReadOnlyList<string> archives, FbmeOutputMode output, string? outputDir = null)
    {
        ArgumentNullException.ThrowIfNull(e);
        return new FbmeRequest
        {
            Archives = archives,
            HintArchiveCount = e.Hints.ArchiveCount,
            HintTotalBytes = e.Hints.TotalBytes,
            HintExpectedEntries = e.Hints.ExpectedEntries,
            Kind = e.Kind switch
            {
                ArchiveKind.Zip => FbmeArchiveKind.Zip,
                ArchiveKind.Cab => FbmeArchiveKind.Cab,
                ArchiveKind.ZipWithCab => FbmeArchiveKind.ZipWithCab,
                ArchiveKind.CabWithZip => FbmeArchiveKind.CabWithZip,
                ArchiveKind.CabWithCab => FbmeArchiveKind.CabWithCab,
                _ => throw new ArgumentOutOfRangeException(nameof(e), $"extract.kind {e.Kind} is not read by fbme"),
            },
            Format = NullIfEmpty(e.Format),
            InnerFormat = NullIfEmpty(e.InnerFormat),
            Folder = NullIfEmpty(e.Folder),
            Extensions = e.Match.Extensions,
            Globs = e.Match.Globs,
            PathGlobs = e.Match.PathGlobs,
            Recursive = e.Match.Recursive,
            CaseSensitive = e.Match.CaseSensitive,
            Output = output,
            CallbackSerial = e.Callback.Serial,
            CallbackChunked = e.Callback.Chunked,
            ChunkSize = checked(e.Callback.ChunkSizeKb * 1024),
            SkipCrcCheck = e.Callback.SkipCrcCheck,
            IoMode = e.IoMode switch
            {
                IoMode.Auto => FbmeIoMode.Auto,
                IoMode.Read => FbmeIoMode.Read,
                IoMode.Map => FbmeIoMode.Map,
                _ => throw new ArgumentOutOfRangeException(nameof(e)),
            },
            OutputDir = outputDir,
            FolderLayout = e.FolderOutput.Layout switch
            {
                FolderLayout.PerArchive => FbmeFolderLayout.PerArchive,
                FolderLayout.RelativeToFolder => FbmeFolderLayout.RelativeToFolder,
                FolderLayout.Flat => FbmeFolderLayout.Flat,
                _ => throw new ArgumentOutOfRangeException(nameof(e)),
            },
            Overwrite = e.FolderOutput.Overwrite switch
            {
                OverwriteMode.Replace => FbmeOverwrite.Replace,
                OverwriteMode.Skip => FbmeOverwrite.Skip,
                OverwriteMode.Error => FbmeOverwrite.Error,
                OverwriteMode.Rename => FbmeOverwrite.Rename,
                _ => throw new ArgumentOutOfRangeException(nameof(e)),
            },
            SkipTimestamps = e.FolderOutput.SkipTimestamps,
            SkipAttributes = e.FolderOutput.SkipAttributes,
            Durable = e.FolderOutput.Durable,
            InnerDetect = e.Nested.InnerDetect == InnerDetect.Magic ? FbmeInnerDetect.ByMagic : FbmeInnerDetect.ByExtension,
            InnerFolder = e.Nested.InnerFolder,
            InnerZipMode = e.Nested.InnerZipMode == InnerZipMode.Materialize ? FbmeInnerZipMode.Materialize : FbmeInnerZipMode.Stream,
        };
    }

    public static FbmpContextOptions ToFbmpContextOptions(ParseContextConfig c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new FbmpContextOptions
        {
            Threads = c.Threads,
            MemoryBudget = checked(c.MemoryBudgetMb * Mb),
            MaxCpuPercent = c.MaxCpuPercent,
            MemoryBudgetPercent = c.MemoryBudgetPercent,
            MaxMemoryBudget = checked(c.MaxMemoryBudgetMb * Mb),
        };
    }

    public static FbmpSessionOptions ToFbmpSessionOptions(ParseOptionsConfig o)
    {
        ArgumentNullException.ThrowIfNull(o);
        return new FbmpSessionOptions
        {
            CopyStrings = o.CopyStrings,
            LineNumbers = o.LineNumbers,
            Multiline = o.Multiline,
            KeepMalformed = o.KeepMalformed,
            AssumeSorted = o.AssumeSorted,
            DefaultYear = o.DefaultYear,
            MaxRecords = o.MaxRecords,
            Encoding = o.Encoding switch
            {
                TextEncoding.Auto => FbmpEncoding.Auto,
                TextEncoding.Utf8 => FbmpEncoding.Utf8,
                TextEncoding.Utf16Le => FbmpEncoding.Utf16Le,
                TextEncoding.Utf16Be => FbmpEncoding.Utf16Be,
                TextEncoding.Windows1250 => FbmpEncoding.Windows1250,
                TextEncoding.Windows1251 => FbmpEncoding.Windows1251,
                TextEncoding.Windows1252 => FbmpEncoding.Windows1252,
                TextEncoding.Windows1253 => FbmpEncoding.Windows1253,
                TextEncoding.Windows1254 => FbmpEncoding.Windows1254,
                TextEncoding.Windows1255 => FbmpEncoding.Windows1255,
                TextEncoding.Windows1256 => FbmpEncoding.Windows1256,
                TextEncoding.Windows1257 => FbmpEncoding.Windows1257,
                TextEncoding.Windows1258 => FbmpEncoding.Windows1258,
                TextEncoding.Iso88591 => FbmpEncoding.Iso8859_1,
                TextEncoding.Iso88592 => FbmpEncoding.Iso8859_2,
                TextEncoding.Iso88597 => FbmpEncoding.Iso8859_7,
                TextEncoding.Iso885915 => FbmpEncoding.Iso8859_15,
                _ => throw new ArgumentOutOfRangeException(nameof(o)),
            },
        };
    }

    /// <summary>Builds the fbmp filter. Null means keep every record. The caller disposes the result.</summary>
    public static FbmpFilter? CompileFilter(FilterNode? node) => node is null ? null : Compile(node);

    /// <summary>
    /// Builds the fbmp tags of a workflow's rule steps, in config order: rule 0's steps, then rule 1's, ….
    /// Tag k is mask bit k + 1 (bit 0 is parse.filter). Empty without rules. The caller disposes the result.
    /// </summary>
    public static RuleTags CompileRuleTags(RulesConfig? rules)
    {
        var tags = new RuleTags();
        if (rules is null)
        {
            return tags;
        }
        try
        {
            for (int r = 0; r < rules.Entries.Count; r++)
            {
                for (int s = 0; s < rules.Entries[r].Steps.Count; s++)
                {
                    tags.Add(Compile(rules.Entries[r].Steps[s].Filter), r, s);
                }
            }
        }
        catch
        {
            tags.Dispose();
            throw;
        }
        return tags;
    }

    private static FbmpFilter Compile(FilterNode f) => Compile(f, FbmpOps);

    private static readonly FilterOps<FbmpFilter> FbmpOps = new(
        FbmpFilter.All, FbmpFilter.None, FbmpFilter.TimeRange,
        (op, value, ci) => FbmpFilter.Text((FbmpTextOp)op, value, ci),
        (key, op, value, ci) => FbmpFilter.Attribute(key, (FbmpTextOp)op, value, ci),
        FbmpFilter.Regex, FbmpFilter.And, FbmpFilter.Or, FbmpFilter.Not);

    /// <summary>Builds a filter with one library's filter functions. Text ops: 0 contains, 1 equals, 2 prefix, 3 exists.</summary>
    internal static T Compile<T>(FilterNode f, FilterOps<T> ops) where T : class, IDisposable
    {
        IReadOnlyList<string> names = f.Operators();
        if (names.Count != 1)
        {
            throw new ArgumentException($"A filter node needs exactly one operator, not {names.Count}.", nameof(f));
        }
        switch (names[0])
        {
            case "all": return ops.All();
            case "none": return ops.None();
            case "timeRange": return ops.TimeRange(f.TimeRange!.From, f.TimeRange.To);
            case "contains": return Text(f, 0, f.Contains!, ops);
            case "equals": return Text(f, 1, f.EqualTo!, ops);
            case "prefix": return Text(f, 2, f.Prefix!, ops);
            case "exists": return ops.Attribute(f.Attribute!, 3, "", false);
            case "regex": return ops.Regex(f.Attribute, f.Regex!, f.CaseInsensitive);
            case "not":
                using (T inner = Compile(f.Not!, ops))
                {
                    return ops.Not(inner);
                }
            default:
                return Combine(names[0] == "and" ? f.And! : f.Or!, names[0] == "and", ops);
        }
    }

    private static T Text<T>(FilterNode f, int op, string value, FilterOps<T> ops) where T : class, IDisposable =>
        f.Attribute is null ? ops.Text(op, value, f.CaseInsensitive) : ops.Attribute(f.Attribute, op, value, f.CaseInsensitive);

    private static T Combine<T>(IReadOnlyList<FilterNode> items, bool and, FilterOps<T> ops) where T : class, IDisposable
    {
        if (items.Count == 0)
        {
            throw new ArgumentException($"'{(and ? "and" : "or")}' needs at least one filter.", nameof(items));
        }
        T acc = Compile(items[0], ops);
        for (int i = 1; i < items.Count; i++)
        {
            using T next = Compile(items[i], ops);
            using T previous = acc;
            acc = and ? ops.And(previous, next) : ops.Or(previous, next);
        }
        return acc;
    }

    /// <summary>Reporter keys that hold file paths. Relative ones are resolved (see <see cref="ToFbmdrConfig"/>).</summary>
    public static IReadOnlyList<string> ReporterPathKeys { get; } = ["path", "dead_letter_path", "ca_file", "plugin"];

    /// <summary>
    /// The fbmdr config text: the report section with <c>input.format</c> set to ndjson and, with
    /// <paramref name="standardColumns"/>, the standard columns and one column per listed attribute
    /// (<see cref="ReportColumns"/>). With
    /// <paramref name="resolvePath"/>, relative reporter paths and <c>runtime.plugin_dirs</c> are made
    /// absolute, so a run does not depend on the process's current folder. "-" (stdout) is kept.
    /// </summary>
    public static string ToFbmdrConfig(
        JsonObject report, Func<string, string>? resolvePath = null, bool standardColumns = true,
        IReadOnlyList<string>? extraAttributes = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var copy = (JsonObject)report.DeepClone();
        if (resolvePath is not null)
        {
            if (copy["reporters"] is JsonArray reporters)
            {
                foreach (JsonObject reporter in reporters.OfType<JsonObject>())
                {
                    foreach (string key in ReporterPathKeys)
                    {
                        if (reporter[key] is JsonValue v && v.TryGetValue(out string? p) && p is { Length: > 0 } and not "-")
                        {
                            reporter[key] = resolvePath(p);
                        }
                    }
                }
            }
            if (copy["runtime"]?["plugin_dirs"] is JsonArray dirs)
            {
                for (int i = 0; i < dirs.Count; i++)
                {
                    if (dirs[i] is JsonValue v && v.TryGetValue(out string? p))
                    {
                        dirs[i] = resolvePath(p);
                    }
                }
            }
        }
        if (copy["runtime"] is not JsonObject runtime)
        {
            runtime = new JsonObject();
            copy["runtime"] = runtime;
        }
        if (runtime["chunk_kb"] is null)
        {
            runtime["chunk_kb"] = 2048;
        }
        if (copy["input"] is not JsonObject input)
        {
            input = new JsonObject();
            copy["input"] = input;
        }
        input["format"] = "ndjson";
        if (standardColumns)
        {
            IReadOnlyList<string> attrs = extraAttributes is { Count: > 0 }
                ? [.. ReportColumns.Attributes(copy), .. extraAttributes]
                : ReportColumns.Attributes(copy);
            input["fields"] = ReportColumns.Fields(attrs);
        }
        copy.Remove("attributes");
        return copy.ToJsonString();
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
}

/// <summary>The compiled step filters of a workflow's rules, and which rule and step each one is.</summary>
/// <summary>The tags of a workflow's rule steps for one library, and the rule and step of each.</summary>
public class RuleTags<T> : IDisposable where T : class, IDisposable
{
    private readonly List<T> _filters = [];
    private readonly List<(int Rule, int Step)> _owners = [];

    /// <summary>The tags, for the library's session; null when there are none.</summary>
    public IReadOnlyList<T>? Filters => _filters.Count == 0 ? null : _filters;

    /// <summary>The rule and step of tag <c>k</c> (mask bit <c>k + 1</c>).</summary>
    public IReadOnlyList<(int Rule, int Step)> Owners => _owners;

    internal void Add(T filter, int rule, int step)
    {
        _filters.Add(filter);
        _owners.Add((rule, step));
    }

    public void Dispose()
    {
        foreach (T f in _filters)
        {
            f.Dispose();
        }
        _filters.Clear();
        GC.SuppressFinalize(this);
    }
}

/// <summary>The fbmp tags of a workflow's rule steps.</summary>
public sealed class RuleTags : RuleTags<FbmpFilter>;

/// <summary>One library's filter functions, so one compiler builds filters for each.</summary>
internal sealed record FilterOps<T>(
    Func<T> All,
    Func<T> None,
    Func<long, long, T> TimeRange,
    Func<int, string, bool, T> Text,
    Func<string, int, string, bool, T> Attribute,
    Func<string?, string, bool, T> Regex,
    Func<T, T, T> And,
    Func<T, T, T> Or,
    Func<T, T> Not) where T : class, IDisposable;
