// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fbmcp.Config.Loading;
using System.Text.Json;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbmcp.Config.Store;

namespace Fbmcp.Config.Validation;

/// <summary>
/// Checks a loaded config for problems that need no native library: ranges, required
/// values, consistency between settings, and secrets written in clear text.
/// <see cref="NativeValidator"/> adds the checks that ask the libraries.
/// </summary>
public static partial class ConfigValidator
{
    public static IReadOnlyList<ConfigIssue> ValidateInstance(LoadedConfig<InstanceConfig> loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var v = new Collector(loaded.Source);
        if (loaded.Config is not { } c || loaded.Resolved is not { } r)
        {
            return v.Issues;
        }

        if (c.SchemaVersion != InstanceConfig.CurrentSchemaVersion) v.Error("schemaVersion", $"must be {InstanceConfig.CurrentSchemaVersion}");
        if (string.IsNullOrEmpty(c.InstanceId))
            v.Error("instanceId", "is required: a unique id for this instance (letters, digits, '.', '_', '-')");
        else if (!InstanceIdPattern().IsMatch(r.InstanceId ?? ""))
            v.Error("instanceId", "must be 1-128 letters, digits, '.', '_' or '-'");
        if (string.IsNullOrWhiteSpace(c.Backup.Dir)) v.Error("backup.dir", "must not be empty");
        if (c.Backup.RetentionDays is < 1 or > 36500) v.Error("backup.retentionDays", "must be 1-36500 days, or left out to keep everything");
        ValidateCycle(v, loaded, c.Cycle, r.Cycle);
        if (c.Runtime.MaxConcurrentRuns < 1) v.Error("runtime.maxConcurrentRuns", "must be at least 1");
        if (string.IsNullOrWhiteSpace(c.Runtime.WorkDir)) v.Error("runtime.workDir", "must not be empty");

        for (int i = 0; i < r.Runtime.AllowedInputRoots.Count; i++)
        {
            string root = r.Runtime.AllowedInputRoots[i];
            if (!Directory.Exists(loaded.ResolvePath(root)))
                v.Warning($"runtime.allowedInputRoots[{i}]", $"folder '{root}' does not exist");
        }

        CheckNativePath(v, loaded, "native.fbme", r.Native.Fbme);
        CheckNativePath(v, loaded, "native.fbmp", r.Native.Fbmp);
        CheckNativePath(v, loaded, "native.fbmdr", r.Native.Fbmdr);
        CheckNativePath(v, loaded, "native.fbma", r.Native.Fbma);
        CheckNativePath(v, loaded, "native.fbmq", r.Native.Fbmq);
        ValidateSourceSettings(v, c, r);

        if (!Directory.Exists(loaded.ResolvePath(r.WorkflowsDir)))
            v.Warning("workflowsDir", $"folder '{r.WorkflowsDir}' does not exist");

        if (c.Audit.HmacKey is null)
        {
            if (!c.Audit.AllowUnsigned)
                v.Error("audit.hmacKey", "is required; set it to ${env:NAME}, or set audit.allowUnsigned for local development");
        }
        else
        {
            Secret(v, "audit.hmacKey", c.Audit.HmacKey);
            if (r.Audit.HmacKey is { Length: < 32 } key && key.Length > 0)
                v.Warning("audit.hmacKey", "is shorter than 32 characters");
        }

        if (c.Remote.Enabled)
        {
            if (string.IsNullOrEmpty(r.Remote.BaseUrl))
            {
                v.Error("remote.baseUrl", "is required when remote.enabled is true");
            }
            else if (!Uri.TryCreate(r.Remote.BaseUrl, UriKind.Absolute, out Uri? uri)
                     || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            {
                v.Error("remote.baseUrl", "must be an absolute https URL (http only for localhost)");
            }
            if (c.Remote.Auth.Token is null) v.Error("remote.auth.token", "is required when remote.enabled is true");
            else Secret(v, "remote.auth.token", c.Remote.Auth.Token);
            if (c.Remote.Auth.Type == RemoteAuthType.ApiKey && string.IsNullOrWhiteSpace(c.Remote.Auth.HeaderName))
                v.Error("remote.auth.headerName", "is required for apiKey auth");
            if (c.Runtime.AllowedInputRoots.Count == 0)
                v.Error("runtime.allowedInputRoots", "must list at least one folder when remote.enabled is true");
            if (c.Remote.Workflows.Count == 0)
                v.Warning("remote.workflows", "is empty, so this instance will not sync or run any workflow");
        }
        if (c.Remote.Sync.IntervalSec < 10) v.Error("remote.sync.intervalSec", "must be at least 10");
        for (int i = 0; i < c.Remote.Workflows.Count; i++)
        {
            if (!WorkflowStore.IdPattern().IsMatch(c.Remote.Workflows[i]))
                v.Error($"remote.workflows[{i}]", $"'{c.Remote.Workflows[i]}' is not a valid workflow id");
        }
        return v.Issues;
    }

    /// <summary>Instance ids: they name folders' owners and the agent towards the API.</summary>
    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9._-]{1,128}$")]
    public static partial System.Text.RegularExpressions.Regex InstanceIdPattern();

    private static void ValidateCycle(Collector v, LoadedConfig<InstanceConfig> loaded, CycleConfig c, CycleConfig r)
    {
        if (c.Patterns.Count == 0) v.Error("cycle.patterns", "must list at least one pattern");
        for (int i = 0; i < c.Patterns.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(c.Patterns[i]) || c.Patterns[i].IndexOfAny(['/', '\\']) >= 0)
                v.Error($"cycle.patterns[{i}]", "must be a file name pattern without folders");
        }
        if (c.SettleSec < 0) v.Error("cycle.settleSec", "must not be negative");
        if (c.IntervalSec < 0) v.Error("cycle.intervalSec", "must not be negative");
        else if (c.IntervalSec is > 0 and < 10) v.Error("cycle.intervalSec", "must be 0 or at least 10");
        if (c.IntervalSec > 0 && string.IsNullOrEmpty(c.InputDir))
            v.Error("cycle.inputDir", "is required when cycle.intervalSec is set");
        if (r.InputDir is { Length: > 0 } dir && !Directory.Exists(loaded.ResolvePath(dir)))
            v.Warning("cycle.inputDir", $"folder '{dir}' does not exist");
    }

    /// <summary>
    /// Every check of a workflow before it runs: its load issues, <see cref="ValidateWorkflow(LoadedConfig{WorkflowConfig})"/>,
    /// the instance's <paramref name="policy"/> (remote mode), then <paramref name="nativeCheck"/> if nothing failed so far.
    /// The policy goes before the native check because that one loads <c>parse.plugins</c>.
    /// </summary>
    public static List<ConfigIssue> ValidateWorkflow(
        LoadedConfig<WorkflowConfig> loaded, WorkflowPolicy? policy,
        Func<LoadedConfig<WorkflowConfig>, IReadOnlyList<ConfigIssue>>? nativeCheck)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var issues = loaded.Issues.Concat(ValidateWorkflow(loaded)).ToList();
        if (policy is not null)
        {
            issues.AddRange(policy.Check(loaded));
        }
        if (nativeCheck is not null && !issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            issues.AddRange(nativeCheck(loaded));
        }
        return issues;
    }

    public static IReadOnlyList<ConfigIssue> ValidateWorkflow(LoadedConfig<WorkflowConfig> loaded)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var v = new Collector(loaded.Source);
        if (loaded.Config is not { } c || loaded.Resolved is not { } r)
        {
            return v.Issues;
        }

        string fileId = Path.GetFileNameWithoutExtension(loaded.Source);
        if (c.SchemaVersion != WorkflowConfig.CurrentSchemaVersion) v.Error("schemaVersion", $"must be {WorkflowConfig.CurrentSchemaVersion}");
        if (!WorkflowStore.IdPattern().IsMatch(c.Id))
            v.Error("id", "must be lower-case letters, digits, '-' and '_', at most 64, starting with a letter or digit");
        else if (c.Id != fileId)
            v.Error("id", $"'{c.Id}' does not match the file name '{fileId}.json'");
        if (c.Revision < 0) v.Error("revision", "must not be negative");

        ValidateExtract(v, c);
        ValidateParse(v, loaded, c.Parse, r.Parse);
        ValidateInputKind(v, c.Extract, r.Parse, c.Terminal);
        ValidateReport(v, c.Report);
        ValidateTerminal(v, c.Terminal);
        ValidateSummary(v, c.Summary);
        IReadOnlyList<string> reportAttrs = ReportColumns.Attributes(c.Report);
        ValidateCategories(v, c.Categories, reportAttrs);
        if (c.Derive is { Count: > 0 })
        {
            ValidateDerive(v, c.Derive, reportAttrs, c.Categories);
        }
        if (c.Expand is not null)
        {
            ValidateExpand(v, c.Expand);
        }
        if (c.Rules is { } rules)
        {
            ValidateRules(v, rules);
            ValidateRuleDisplays(v, rules);
            ValidateConditions(v, c, rules);
        }
        if (c.Dataset is { } dataset)
        {
            ValidateDataset(v, c, dataset);
        }
        if (r.Source is { } source)
        {
            ValidateSource(v, r, source);
        }
        return v.Issues;
    }

    /// <summary>
    /// The dataset block (docs/features/datasets.md). A personal field must be a report attribute, because fbmcp-c can
    /// mask only the values it gets as attributes (in the attributes and in the raw line), and it must never be counted:
    /// a category, a summary group or a rule capture would copy its values where nothing masks them.
    /// </summary>
    private static void ValidateDataset(Collector v, WorkflowConfig c, DatasetConfig d)
    {
        IReadOnlyList<string> reportAttrs = ReportColumns.Attributes(c.Report);
        var inReport = new HashSet<string>(reportAttrs, StringComparer.Ordinal);
        var available = new HashSet<string>(reportAttrs, StringComparer.Ordinal);
        foreach (CategoryConfig cat in c.Categories.Entries)
        {
            if (!string.IsNullOrWhiteSpace(cat.Name)) available.Add(cat.Name);
        }
        if (c.Derive is not null)
        {
            foreach (DeriveConfig der in c.Derive)
            {
                if (!string.IsNullOrWhiteSpace(der.Name)) available.Add(der.Name);
            }
        }

        foreach ((string field, DatasetFieldConfig cfg) in d.Fields)
        {
            FieldRole role = cfg.Role;
            string path = $"dataset.fields.{field}";
            if (string.IsNullOrWhiteSpace(field))
                v.Error("dataset.fields", "a field name must not be empty");
            else if (role == FieldRole.Personal && !inReport.Contains(field))
                v.Error(path, "a personal field must be in report.attributes, or fbmcp-c cannot mask it in the raw line");
            else if (role != FieldRole.Time && !available.Contains(field))
                v.Warning(path, "not in report.attributes, categories or derive, so fbmcp-c never sees it");

            if (cfg.Label is not null && cfg.Label.Trim().Length is < 1 or > 64)
                v.Error($"{path}.label", "must be 1-64 characters");
            if (cfg.Unit is not null && cfg.Unit.Trim().Length is < 1 or > 24)
                v.Error($"{path}.unit", "must be 1-24 characters");
        }

        if (d.Group is not null && d.Group.Trim().Length is < 1 or > 64)
        {
            v.Error("dataset.group", "must be 1-64 characters");
        }

        if (d.Dashboard is { } dash)
        {
            if (dash.Role is not null && dash.Role.Trim().Length is < 1 or > 32)
                v.Error("dataset.dashboard.role", "must be 1-32 characters");
            if (dash.Title is not null && dash.Title.Trim().Length is < 1 or > 64)
                v.Error("dataset.dashboard.title", "must be 1-64 characters");
            if (dash.Currency is not null && dash.Currency.Trim().Length is < 1 or > 12)
                v.Error("dataset.dashboard.currency", "must be 1-12 characters");
            if (dash.DefaultRange is not null && dash.DefaultRange is not ("24h" or "7d" or "30d" or "90d" or "12m" or "all"))
                v.Error("dataset.dashboard.defaultRange", "must be 24h, 7d, 30d, 90d, 12m or all");
        }

        string[] times = [.. d.Fields.Where(f => f.Value.Role == FieldRole.Time).Select(f => f.Key)];
        if (times.Length > 1)
            v.Error("dataset.fields", $"at most one time field; found {string.Join(", ", times)}");
        if (d.Shape == DatasetShape.Records && times.Length > 0)
            v.Warning("dataset.fields", "records have no time axis; the time field is kept on the rows but not charted");
        if (d.Shape != DatasetShape.Records && times.Length == 1 && c.Parse.Settings.TryGetValue("time_keys", out string? keys)
            && !keys.Split(',', StringSplitOptions.TrimEntries).Contains(times[0], StringComparer.Ordinal))
            v.Warning($"dataset.fields.{times[0]}", "not in parse.settings.time_keys, so it does not set the row's time");

        ValidateKey(v, c, d, available);
        if (d.Dedupe)
        {
            ValidateDedupe(v, c, d, available);
        }

        // Views are fbmcp-c's tile specs: it checks them when the config is stored. Here only their outline.
        if (d.Views.Count > 20)
            v.Error("dataset.views", "at most 20 views");
        for (int i = 0; i < d.Views.Count; i++)
        {
            if (d.Views[i] is not System.Text.Json.Nodes.JsonObject)
                v.Error($"dataset.views[{i}]", "a view is a JSON object (a tile spec)");
        }

        foreach ((string field, List<string> values) in d.Order)
        {
            string path = $"dataset.order.{field}";
            if (!d.Fields.TryGetValue(field, out DatasetFieldConfig? orderCfg) || orderCfg.Role != FieldRole.Dimension)
                v.Error(path, "must be a field with role dimension");
            if (values.Count is < 1 or > 64)
                v.Error(path, "1 to 64 values");
            if (values.Any(x => string.IsNullOrWhiteSpace(x)))
                v.Error(path, "a value must not be empty");
            else if (values.Distinct(StringComparer.Ordinal).Count() != values.Count)
                v.Error(path, "values must be different");
        }

        if (d.Source is { } source && source.Label.Trim().Length is < 1 or > 32)
            v.Error("dataset.source.label", "must be 1-32 characters");
        if (d.Subject is { } subject)
        {
            if (subject.Label.Trim().Length is < 1 or > 32) v.Error("dataset.subject.label", "must be 1-32 characters");
            if (!available.Contains(subject.Field))
                v.Error("dataset.subject.field", "must be in report.attributes, categories or derive");
            else if (d.Fields.TryGetValue(subject.Field, out DatasetFieldConfig? subjectCfg) && subjectCfg.Role is not (FieldRole.Id or FieldRole.Dimension))
                v.Error("dataset.subject.field", $"its role is {Name(subjectCfg.Role)}; the subject's role must be id or dimension");
        }
        if (d.Labels is { } labels)
        {
            if (labels.One.Trim().Length is < 1 or > 32) v.Error("dataset.labels.one", "must be 1-32 characters");
            if (labels.Many.Trim().Length is < 1 or > 32) v.Error("dataset.labels.many", "must be 1-32 characters");
        }

        var personal = new HashSet<string>(d.Fields.Where(f => f.Value.Role == FieldRole.Personal).Select(f => f.Key), StringComparer.Ordinal);
        if (personal.Count == 0) return;
        if (d.Key is { } k && k.Any(personal.Contains))
            v.Error("dataset.key", "must not be personal");
        for (int i = 0; i < c.Categories.Entries.Count; i++)
        {
            if (personal.Contains(c.Categories.Entries[i].Attr))
                v.Error($"categories.entries[{i}].attr", $"'{c.Categories.Entries[i].Attr}' is personal; its values must not be counted");
        }
        if (c.Derive is not null)
        {
            for (int i = 0; i < c.Derive.Count; i++)
            {
                DeriveConfig der = c.Derive[i];
                if (der.FromAttr is { Length: > 0 } fa && personal.Contains(fa))
                    v.Error($"derive[{i}].fromAttr", $"'{fa}' is personal; derived values must not copy it");
                if (der.Expr is { Length: > 0 } expr && DeriveExpression.TryParse(expr, out DeriveExpression? parsed, out _))
                {
                    foreach (string refAttr in parsed!.ReferencedAttrs)
                    {
                        if (personal.Contains(refAttr))
                            v.Error($"derive[{i}].expr", $"'{refAttr}' is personal; derived values must not read it");
                    }
                }
            }
        }
        for (int i = 0; i < c.Summary.GroupBy.Count; i++)
        {
            string g = c.Summary.GroupBy[i];
            if (g.StartsWith("attrs.", StringComparison.Ordinal) && personal.Contains(g[6..]))
                v.Error($"summary.groupBy[{i}]", $"'{g[6..]}' is personal; its values must not be counted");
        }
        for (int i = 0; i < (c.Rules?.Entries.Count ?? 0); i++)
        {
            IReadOnlyList<RuleCaptureConfig> captures = c.Rules!.Entries[i].Capture;
            for (int j = 0; j < captures.Count; j++)
            {
                if (personal.Contains(captures[j].Attr))
                    v.Error($"rules.entries[{i}].capture[{j}].attr", $"'{captures[j].Attr}' is personal; rule rows are not masked");
            }
        }
    }

    private static void ValidateDerive(Collector v, IReadOnlyList<DeriveConfig> entries, IReadOnlyList<string> reportAttributes, CategoriesConfig categories)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var categoryNames = new HashSet<string>(categories.Entries.Select(e => e.Name), StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; i++)
        {
            DeriveConfig d = entries[i];
            string path = $"derive[{i}]";
            if (string.IsNullOrWhiteSpace(d.Name))
            {
                v.Error($"{path}.name", "must not be empty");
            }
            else if (!AttributeName().IsMatch(d.Name))
            {
                v.Error($"{path}.name", $"'{d.Name}' must be 1-128 letters, digits, '_', '.' or '-'");
            }
            else if (!names.Add(d.Name))
            {
                v.Error($"{path}.name", $"derived field '{d.Name}' appears twice");
            }
            else if (ReportColumns.Standard.Any(col => col.Name == d.Name)
                     || ReportColumns.Run.Any(col => col.Name == d.Name)
                     || ReportColumns.SummaryValues.Contains(d.Name))
            {
                v.Error($"{path}.name", $"'{d.Name}' clashes with a standard column");
            }
            else if (reportAttributes.Contains(d.Name, StringComparer.Ordinal))
            {
                v.Error($"{path}.name", $"'{d.Name}' is also in report.attributes");
            }
            else if (categoryNames.Contains(d.Name))
            {
                v.Error($"{path}.name", $"'{d.Name}' clashes with a category name");
            }

            int sources = 0;
            if (!string.IsNullOrEmpty(d.FromAttr)) sources++;
            if (!string.IsNullOrEmpty(d.FromFile)) sources++;
            if (!string.IsNullOrEmpty(d.FromArchive)) sources++;
            if (!string.IsNullOrEmpty(d.FromPath)) sources++;
            if (!string.IsNullOrEmpty(d.FromSheet)) sources++;
            if (!string.IsNullOrEmpty(d.Expr)) sources++;
            if (d.DateDiffDays is not null) sources++;
            if (sources != 1)
                v.Error(path, "must set exactly one source (fromAttr, fromFile, fromArchive, fromPath, fromSheet, expr or dateDiffDays)");

            if (d.FromFile is { Length: > 0 }) CheckRegex(v, $"{path}.fromFile", d.FromFile);
            if (d.FromArchive is { Length: > 0 }) CheckRegex(v, $"{path}.fromArchive", d.FromArchive);
            if (d.FromPath is { Length: > 0 }) CheckRegex(v, $"{path}.fromPath", d.FromPath);
            if (d.FromSheet is { Length: > 0 }) CheckRegex(v, $"{path}.fromSheet", d.FromSheet);
            if (d.Regex is { Length: > 0 }) CheckRegex(v, $"{path}.regex", d.Regex);
            if (d.Rules is not null)
            {
                for (int r = 0; r < d.Rules.Count; r++)
                {
                    CategoryRuleConfig rule = d.Rules[r];
                    if (string.IsNullOrWhiteSpace(rule.Value)) v.Error($"{path}.rules[{r}].value", "must not be empty");
                    if (string.IsNullOrEmpty(rule.Regex)) v.Error($"{path}.rules[{r}].regex", "must not be empty");
                    else CheckRegex(v, $"{path}.rules[{r}].regex", rule.Regex);
                }
            }
            if (d.Buckets is not null)
            {
                if (d.Buckets.Count is < 1 or > 64) v.Error($"{path}.buckets", "must have 1-64 buckets");
                for (int b = 0; b < d.Buckets.Count; b++)
                {
                    DeriveBucketConfig bk = d.Buckets[b];
                    if (string.IsNullOrWhiteSpace(bk.Label)) v.Error($"{path}.buckets[{b}].label", "must not be empty");
                    if (bk.Min is null && bk.Max is null) v.Error($"{path}.buckets[{b}]", "must set min, max or both");
                    else if (bk.Min is { } lo && bk.Max is { } hi && lo >= hi) v.Error($"{path}.buckets[{b}]", "min must be less than max");
                }
            }
            if (d.Expr is not null)
            {
                if (!DeriveExpression.TryParse(d.Expr, out _, out string? err))
                    v.Error($"{path}.expr", err ?? "invalid expression");
                if (d.Regex is { Length: > 0 } || d.Map is { Count: > 0 } || d.Rules is { Count: > 0 })
                    v.Error($"{path}.expr", "cannot be combined with regex, map or rules (use buckets to band numeric results)");
            }
            if (d.DateDiffDays is not null)
            {
                if (string.IsNullOrWhiteSpace(d.DateDiffDays.From))
                    v.Error($"{path}.dateDiffDays.from", "must not be empty");
                if (string.IsNullOrWhiteSpace(d.DateDiffDays.To))
                    v.Error($"{path}.dateDiffDays.to", "must not be empty");
                if (d.Regex is { Length: > 0 } || d.Map is { Count: > 0 } || d.Rules is { Count: > 0 })
                    v.Error($"{path}.dateDiffDays", "cannot be combined with regex, map or rules (use buckets to band numeric results)");
            }
            if (d.MaxLength is < 0 or > 512)
                v.Error($"{path}.maxLength", "must be 0-512 (0 means 128)");
        }
    }

    private static void ValidateExpand(Collector v, ExpandConfig e)
    {
        if (string.IsNullOrWhiteSpace(e.StartAttr))
            v.Error("expand.startAttr", "must not be empty");
        if (string.IsNullOrWhiteSpace(e.EndAttr))
            v.Error("expand.endAttr", "must not be empty");
        if (string.IsNullOrWhiteSpace(e.NightAttr) || !AttributeName().IsMatch(e.NightAttr))
            v.Error("expand.nightAttr", "must be a valid attribute name");
        if (e.MaxNights is < 1 or > 366)
            v.Error("expand.maxNights", "must be 1-366");
    }

    /// <summary>An http reporter whose URL path ends in /ingest/rows: fbmcp-c's (docs/features/segments.md).</summary>
    /// <summary>The row's terminal, as a key field.</summary>
    public const string KeySource = "@source";

    /// <summary>The row's time, as a key field.</summary>
    public const string KeyTime = "@time";

    /// <summary>
    /// <c>dataset.key</c>: one field with role id, or a list of fields that together identify a thing,
    /// where <see cref="KeySource"/> and <see cref="KeyTime"/> stand for the row's terminal and time.
    /// </summary>
    private static void ValidateKey(Collector v, WorkflowConfig c, DatasetConfig d, HashSet<string> available)
    {
        if (d.Key is not { } key) return;
        if (key.Count == 0)
        {
            v.Error("dataset.key", "must name at least one field");
            return;
        }
        if (key.Count == 1)
        {
            string only = key[0];
            if (only is KeySource or KeyTime)
            {
                return;
            }
            if (!available.Contains(only))
                v.Error("dataset.key", "must be in report.attributes or derive");
            else if (d.Fields.TryGetValue(only, out DatasetFieldConfig? keyCfg) && keyCfg.Role != FieldRole.Id)
                v.Error("dataset.key", $"its role is {Name(keyCfg.Role)}; the key's role must be id");
            return;
        }
        if (key.Count > 8) v.Error("dataset.key", "at most 8 fields");
        if (key.Distinct(StringComparer.Ordinal).Count() != key.Count) v.Error("dataset.key", "a field is listed twice");
        for (int i = 0; i < key.Count; i++)
        {
            string f = key[i];
            if (f is KeySource or KeyTime) continue;
            if (!available.Contains(f))
                v.Error($"dataset.key[{i}]", $"'{f}' must be in report.attributes, categories or derive, or be @source or @time");
            else if (d.Fields.TryGetValue(f, out DatasetFieldConfig? cfg) && cfg.Role == FieldRole.Measure)
                v.Error($"dataset.key[{i}]", $"'{f}' is a measure; a key is made of ids, dimensions, times or text");
        }
    }

    /// <summary>
    /// <c>dataset.dedupe</c> (docs/features/datasets.md): fbmcp-c keeps each row once and computes the totals from the rows
    /// it stores, so every field the totals read must reach it, and the rows must go to fbmcp-c.
    /// </summary>
    private static void ValidateDedupe(Collector v, WorkflowConfig c, DatasetConfig d, HashSet<string> available)
    {
        if (!(c.Report["reporters"] is System.Text.Json.Nodes.JsonArray rs && rs.OfType<System.Text.Json.Nodes.JsonObject>().Any(IsFbmcpRows)))
            v.Error("dataset.dedupe", "needs a report reporter of type http to fbmcp-c's /ingest/rows: fbmcp-c keeps each row once");
        foreach ((string field, DatasetFieldConfig cfg) in d.Fields)
        {
            if (cfg.Role is FieldRole.Measure or FieldRole.Dimension && !available.Contains(field))
                v.Error($"dataset.fields.{field}", "with dedupe, fbmcp-c computes the totals from the rows it stores: put the field in report.attributes, categories or derive");
        }
        for (int i = 0; i < c.Summary.GroupBy.Count; i++)
        {
            string g = c.Summary.GroupBy[i];
            if (g.StartsWith("attrs.", StringComparison.Ordinal) && !available.Contains(g["attrs.".Length..]))
                v.Error($"summary.groupBy[{i}]", $"with dedupe, fbmcp-c computes the summary from the rows it stores: put '{g["attrs.".Length..]}' in report.attributes, categories or derive");
        }
        IReadOnlyList<RuleConfig> rules = c.Rules?.Entries ?? [];
        for (int i = 0; i < rules.Count; i++)
        {
            if (!rules[i].WritesRows)
                v.Error($"rules.entries[{i}].rows", "with dedupe, fbmcp-c keeps each flow instance once and counts the rules from them: the rule needs its rows");
        }
    }

    private static bool IsFbmcpRows(System.Text.Json.Nodes.JsonObject reporter) =>
        (string?)reporter["type"] == "http" && (string?)reporter["url"] is { } url
        && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
        && uri.AbsolutePath.TrimEnd('/').EndsWith("/ingest/rows", StringComparison.OrdinalIgnoreCase);

    private static string Name(FieldRole r) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(r.ToString());

    /// <summary>
    /// Plain files and workbooks are read by fbmcp-w, not fbme: archive settings do not apply, and a
    /// workbook's sheets reach fbmp as CSV that fbmcp-w writes (docs/features/extraction.md).
    /// </summary>
    private static void ValidateInputKind(Collector v, ExtractConfig e, ParseConfig resolved, TerminalConfig t)
    {
        if (t.Kind is { } tk && !tk.IsArchive())
            v.Error("terminal.kind", $"'{Name(tk)}' is not an archive kind");
        if (e.Kind.IsArchive())
        {
            if (e.Sheets.Count > 0) v.Warning("extract.sheets", "is used only by kind 'xlsx'");
            return;
        }
        string kind = Name(e.Kind);
        if (!string.IsNullOrEmpty(e.Format)) v.Error("extract.format", $"cannot be used with kind '{kind}'");
        if (!string.IsNullOrEmpty(e.InnerFormat)) v.Error("extract.innerFormat", $"cannot be used with kind '{kind}'");
        if (!string.IsNullOrEmpty(e.Folder)) v.Error("extract.folder", $"cannot be used with kind '{kind}': inputs are not archives");
        // In a cycle, globs and extensions on the input's name pick which files this workflow reads.
        if (e.Match.PathGlobs.Count > 0) v.Error("extract.match.pathGlobs", $"cannot be used with kind '{kind}': inputs are not archives; use globs");
        if (e.Match.Recursive) v.Error("extract.match.recursive", $"cannot be used with kind '{kind}': inputs are not archives");
        if (e.Nested != new NestedConfig()) v.Error("extract.nested", $"cannot be used with kind '{kind}'");
        if (e.Strategy != ExtractStrategy.Auto) v.Error("extract.strategy", $"must be 'auto' with kind '{kind}'");
        if (t.Source == TerminalSource.ArchiveFile)
            v.Error("terminal.source", $"'archiveFile' needs an archive; with kind '{kind}' use archiveName, machineName or none");
        if (e.Kind == ArchiveKind.File)
        {
            if (e.Sheets.Count > 0) v.Warning("extract.sheets", "is used only by kind 'xlsx'");
            return;
        }
        if (resolved.Parser != "csv")
            v.Error("parse.parser", "must be 'csv' with kind 'xlsx': each sheet is read as CSV");
        foreach (string key in ParserCatalog.XlsxFixedKeys.Where(resolved.Settings.ContainsKey))
            v.Error($"parse.settings.{key}", "is set by fbmcp-w for kind 'xlsx' (the first row of a sheet is its header)");
        for (int i = 0; i < e.Sheets.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(e.Sheets[i])) v.Error($"extract.sheets[{i}]", "must not be empty");
        }
    }

    private static void ValidateExtract(Collector v, WorkflowConfig c)
    {
        ExtractConfig e = c.Extract;
        if (e.SkipRows is < 0 or > 1000) v.Error("extract.skipRows", "must be 0-1000");
        if (e.SkipRows > 0 && e.Kind.IsArchive()) v.Warning("extract.skipRows", "is used only by kind 'file' or 'xlsx'");
        NonNegative(v, "extract.context.threads", e.Context.Threads);
        NonNegative(v, "extract.context.maxOpenArchives", e.Context.MaxOpenArchives);
        NonNegative(v, "extract.context.maxActiveArchives", e.Context.MaxActiveArchives);
        NonNegative(v, "extract.context.maxInnerArchives", e.Context.MaxInnerArchives);
        Percent(v, "extract.context.maxCpuPercent", e.Context.MaxCpuPercent);
        Percent(v, "extract.context.memoryBudgetPercent", e.Context.MemoryBudgetPercent);

        // The C API offers no way to add formats to a context, so only the built-in names work.
        string[] formats = ["zip", "cab"];
        if (e.Format is { Length: > 0 } f && !formats.Contains(f))
            v.Error("extract.format", $"'{f}' is not a known format (zip, cab)");
        if (e.InnerFormat is { Length: > 0 } inner)
        {
            if (!formats.Contains(inner)) v.Error("extract.innerFormat", $"'{inner}' is not a known format (zip, cab)");
            if (string.IsNullOrEmpty(e.Format)) v.Error("extract.innerFormat", "needs extract.format");
        }
        if (!string.IsNullOrEmpty(e.Format) && e.Kind != ArchiveKind.Zip)
            v.Warning("extract.kind", "is ignored because extract.format is set");

        bool nested = e.Kind is ArchiveKind.ZipWithCab or ArchiveKind.CabWithZip or ArchiveKind.CabWithCab
                      || !string.IsNullOrEmpty(e.InnerFormat);
        if (!nested && e.Nested != new NestedConfig())
            v.Warning("extract.nested", "is ignored for archives that are not nested");

        for (int i = 0; i < e.Match.Extensions.Count; i++)
        {
            if (!e.Match.Extensions[i].StartsWith('.'))
                v.Warning($"extract.match.extensions[{i}]", $"'{e.Match.Extensions[i]}' does not start with '.'");
        }
        // skipCrcCheck applies to every strategy; the other callback settings only to callback mode.
        if (e.Strategy is ExtractStrategy.Locations or ExtractStrategy.Folder && e.Callback with { SkipCrcCheck = false } != new CallbackConfig())
            v.Warning("extract.callback", $"is ignored with strategy '{Name(e.Strategy)}'");
        if (e.Strategy is not (ExtractStrategy.Folder) && e.FolderOutput != new FolderOutputConfig())
            v.Warning("extract.folderOutput", $"is ignored with strategy '{Name(e.Strategy)}'");
        if (e.Callback.ChunkSizeKb > 0 && !e.Callback.Chunked)
            v.Warning("extract.callback.chunkSizeKb", "is ignored unless extract.callback.chunked is true");
    }

    private static void ValidateParse(Collector v, LoadedConfig<WorkflowConfig> loaded, ParseConfig p, ParseConfig resolved)
    {
        NonNegative(v, "parse.context.threads", p.Context.Threads);
        Percent(v, "parse.context.maxCpuPercent", p.Context.MaxCpuPercent);
        Percent(v, "parse.context.memoryBudgetPercent", p.Context.MemoryBudgetPercent);
        if (p.Options.DefaultYear is < 0 or > 9999) v.Error("parse.options.defaultYear", "must be 0 or a year");

        if (p.DecimalMark is not ("." or ","))
            v.Error("parse.decimal", "must be \".\" or \",\"");
        else if (p.DecimalComma() && p.Parser == "jsonl")
            v.Error("parse.decimal", "JSON writes numbers with a decimal point");

        if (string.IsNullOrWhiteSpace(p.Parser))
        {
            v.Error("parse.parser", "must not be empty");
        }
        else if (ParserCatalog.Keys.TryGetValue(p.Parser, out IReadOnlyList<string>? keys))
        {
            foreach (string key in p.Settings.Keys.Where(k => !keys.Contains(k)))
            {
                string known = keys.Count == 0 ? "none" : string.Join(", ", keys);
                v.Warning($"parse.settings.{key}", $"is not a setting of the '{p.Parser}' parser, so fbmp ignores it (known: {known})");
            }
            foreach (var (key, value) in resolved.Settings)
            {
                if (ParserCatalog.BooleanKeys.Contains(key) && !ParserCatalog.BooleanValues.Contains(value))
                    v.Error($"parse.settings.{key}", $"'{value}' is not a boolean");
            }
            if (p.Parser == "pattern" && !p.Settings.ContainsKey("pattern"))
                v.Error("parse.settings.pattern", "is required by the 'pattern' parser");
            if (p.Parser == "xml") ValidateXmlSettings(v, resolved.Settings);
            if (p.Parser == "csv" && resolved.Settings.TryGetValue("delimiter", out string? d)
                && d is not ("tab" or "\\t") && d.Length != 1)
                v.Error("parse.settings.delimiter", "must be one character or \"tab\"");
            if (p.Parser == "csv" && resolved.Settings.TryGetValue("quote", out string? q) && q.Length != 1)
                v.Error("parse.settings.quote", "must be one character");
            if (resolved.Settings.TryGetValue("date_order", out string? order) && !ParserCatalog.DateOrders.Contains(order))
                v.Error("parse.settings.date_order", $"'{order}' is not a date order (auto, dmy, mdy, ymd)");
            if (p.Parser == "syslog" && resolved.Settings.TryGetValue("year", out string? y)
                && !int.TryParse(y, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                v.Error("parse.settings.year", "must be a year");
        }

        if (p.Filter is not null)
        {
            ValidateFilter(v, "parse.filter", p.Filter);
        }

        for (int i = 0; i < resolved.Plugins.Count; i++)
        {
            string path = loaded.ResolvePath(resolved.Plugins[i]);
            if (!File.Exists(path) && !Directory.Exists(path))
                v.Error($"parse.plugins[{i}]", $"'{resolved.Plugins[i]}' does not exist");
        }
    }

    /// <summary>
    /// The xml parser's paths (fbmp docs/features/parsers.md, xml): record_path is required, and each inherited
    /// path is an ancestor of the records. fbmp refuses the session otherwise, so the error comes here first.
    /// </summary>
    private static void ValidateXmlSettings(Collector v, Dictionary<string, string> settings)
    {
        static string[]? Steps(string path)
        {
            path = path.Trim();
            if (path.Length < 2 || path[0] != '/') return null;
            string[] steps = path[1..].Split('/');
            return steps.Any(s => s.Trim().Length == 0) ? null : [.. steps.Select(s => s.Trim().Split(':')[^1])];
        }
        if (!settings.TryGetValue("record_path", out string? recordPath) || Steps(recordPath) is not { } record)
        {
            v.Error("parse.settings.record_path", "is required by the 'xml' parser: the path of the record elements, like \"/Reservations/Reservation\"");
            return;
        }
        if (settings.TryGetValue("inherit", out string? inherit))
        {
            foreach (string part in inherit.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0))
            {
                if (Steps(part) is not { } steps || steps.Length >= record.Length || !steps.SequenceEqual(record.Take(steps.Length)))
                    v.Error("parse.settings.inherit", $"'{part}' is not an ancestor of the records ({recordPath.Trim()})");
            }
        }
        if (settings.TryGetValue("max_depth", out string? depth)
            && (!int.TryParse(depth, NumberStyles.None, CultureInfo.InvariantCulture, out int d) || d < record.Length || d > 1024))
            v.Error("parse.settings.max_depth", $"must be a number from {record.Length} (the depth of record_path) to 1024");
    }

    private static void ValidateFilter(Collector v, string path, FilterNode f)
    {
        IReadOnlyList<string> ops = f.Operators();
        if (ops.Count != 1)
        {
            v.Error(path, ops.Count == 0
                ? "needs one operator (all, none, timeRange, contains, equals, prefix, exists, regex, and, or, not)"
                : $"has {ops.Count} operators ({string.Join(", ", ops)}); use one per node, combined with and/or");
            return;
        }
        string op = ops[0];
        bool text = op is "contains" or "equals" or "prefix" or "regex";
        if (f.Attribute is not null && !(text || op == "exists"))
            v.Warning($"{path}.attribute", $"is ignored by '{op}'");
        if (f.Attribute is "")
            v.Error($"{path}.attribute", "must not be empty");
        if (f.CaseInsensitive && !text)
            v.Warning($"{path}.caseInsensitive", $"is ignored by '{op}'");

        switch (op)
        {
            case "all" when f.All != true:
            case "none" when f.None != true:
                v.Error($"{path}.{op}", "must be true");
                break;
            case "exists":
                if (f.Exists != true) v.Error($"{path}.exists", "must be true");
                if (f.Attribute is null) v.Error($"{path}.attribute", "is required by 'exists'");
                break;
            case "timeRange" when f.TimeRange!.From >= f.TimeRange.To:
                v.Error($"{path}.timeRange", "from must be before to");
                break;
            case "and" or "or":
                IReadOnlyList<FilterNode> items = op == "and" ? f.And! : f.Or!;
                if (items.Count == 0) v.Error($"{path}.{op}", "must not be empty");
                for (int i = 0; i < items.Count; i++)
                {
                    ValidateFilter(v, $"{path}.{op}[{i}]", items[i]);
                }
                break;
            case "not":
                ValidateFilter(v, $"{path}.not", f.Not!);
                break;
        }
    }

    private static void ValidateReport(Collector v, JsonObject report)
    {
        if (report["reporters"] is not JsonArray reporters || reporters.Count == 0)
        {
            v.Error("report.reporters", "must list at least one reporter");
        }
        else
        {
            for (int i = 0; i < reporters.Count; i++)
            {
                if (reporters[i] is not JsonObject r || r["type"]?.GetValueKind() != System.Text.Json.JsonValueKind.String)
                    v.Error($"report.reporters[{i}]", "must be an object with a string \"type\"");
            }
        }

        if (report["input"] is JsonObject input)
        {
            if (input["format"] is { } format && format.ToString() != "ndjson")
                v.Error("report.input.format", "must be left out or \"ndjson\": the bridge always sends NDJSON");
            if (input["fields"] is not null)
                v.Error("report.input.fields", "is set by fbmcp-w: list the attributes to report in report.attributes");
        }

        if (report["attributes"] is null)
        {
            return;
        }
        if (report["attributes"] is not JsonArray attributes)
        {
            v.Error("report.attributes", "must be an array of attribute names");
            return;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < attributes.Count; i++)
        {
            if (attributes[i] is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
            {
                v.Error($"report.attributes[{i}]", "must be a string");
                continue;
            }
            string name = value.GetValue<string>();
            if (!AttributeName().IsMatch(name))
                v.Error($"report.attributes[{i}]", $"'{name}' must be 1-128 letters, digits, '_', '.' or '-'");
            else if (ReportColumns.Standard.Any(col => col.Name == name))
                v.Error($"report.attributes[{i}]", $"'{name}' is a standard column of every row; an attribute cannot use its name");
            else if (!seen.Add(name))
                v.Error($"report.attributes[{i}]", $"'{name}' is listed twice");
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$")]
    private static partial Regex AttributeName();

    private static void ValidateTerminal(Collector v, TerminalConfig t)
    {
        bool regex = t.Source is TerminalSource.ArchiveName or TerminalSource.ArchiveFile;
        if (regex)
        {
            if (string.IsNullOrEmpty(t.Pattern)) v.Error("terminal.pattern", $"is required by source '{SourceName(t.Source)}'");
            else CheckTerminalRegex(v, "terminal.pattern", t.Pattern, needGroup: true);
        }
        else if (t.Pattern is not null)
        {
            v.Warning("terminal.pattern", $"is ignored with source '{SourceName(t.Source)}'");
        }

        if (t.Source == TerminalSource.ArchiveFile)
        {
            if (string.IsNullOrWhiteSpace(t.File)) v.Error("terminal.file", "is required by source 'archiveFile'");
            if (t.MaxFileKb < 1) v.Error("terminal.maxFileKb", "must be at least 1");
            if (t.Archive is { } a)
            {
                if (string.IsNullOrEmpty(a.Match)) v.Error("terminal.archive.match", "is required");
                else CheckTerminalRegex(v, "terminal.archive.match", a.Match, needGroup: false);
                if (string.IsNullOrWhiteSpace(a.Name)) v.Error("terminal.archive.name", "is required");
                else if (a.Name.IndexOfAny(['/', '\\']) >= 0) v.Error("terminal.archive.name", "must be a file name, without folders");
                else if (!string.IsNullOrEmpty(a.Match)) CheckPlaceholders(v, a);
            }
        }
        else
        {
            if (t.File is not null) v.Warning("terminal.file", $"is ignored with source '{SourceName(t.Source)}'");
            if (t.Archive is not null) v.Warning("terminal.archive", $"is ignored with source '{SourceName(t.Source)}'");
            if (t.Kind is not null) v.Warning("terminal.kind", $"is ignored with source '{SourceName(t.Source)}'");
        }

        if (t.OnMissing.Action == TerminalMissingAction.Value && string.IsNullOrEmpty(t.OnMissing.Value))
            v.Error("terminal.onMissing.value", "is required by action 'value'");
        if (t.OnMissing.Action != TerminalMissingAction.Value && t.OnMissing.Value is not null)
            v.Warning("terminal.onMissing.value", "is used only by action 'value'");
    }

    /// <summary>Every {name} in terminal.archive.name must be a named group of terminal.archive.match.</summary>
    private static void CheckPlaceholders(Collector v, TerminalArchiveConfig a)
    {
        string[] groups;
        try
        {
            groups = new System.Text.RegularExpressions.Regex(a.Match).GetGroupNames();
        }
        catch (ArgumentException)
        {
            return; // Reported by CheckTerminalRegex.
        }
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(a.Name, @"\{([A-Za-z0-9_]+)\}"))
        {
            if (!groups.Contains(m.Groups[1].Value))
                v.Error("terminal.archive.name", $"uses {{{m.Groups[1].Value}}}, which is not a named group of terminal.archive.match");
        }
    }

    private static void CheckTerminalRegex(Collector v, string path, string pattern, bool needGroup)
    {
        try
        {
            var re = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (needGroup && !re.GetGroupNames().Contains("terminal") && re.GetGroupNumbers().Length < 2)
                v.Error(path, "needs a group with the terminal: (?<terminal>...) or (...)");
        }
        catch (ArgumentException ex)
        {
            v.Error(path, $"is not a valid regex: {ex.Message}");
        }
    }

    private static void ValidateSummary(Collector v, SummaryConfig s)
    {
        if (s.GroupBy.Count == 0) v.Error("summary.groupBy", "must list at least one key");
        var columns = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < s.GroupBy.Count; i++)
        {
            string key = s.GroupBy[i];
            bool attr = key.StartsWith("attrs.", StringComparison.Ordinal) && key.Length > "attrs.".Length;
            if (!attr && !ReportColumns.GroupKeys.Contains(key))
            {
                v.Error($"summary.groupBy[{i}]", $"'{key}' is not a group key (terminal, archive, file, day, attrs.<key>)");
                continue;
            }
            string column = ReportColumns.GroupColumn(key);
            if (!columns.Add(column))
                v.Error($"summary.groupBy[{i}]", $"column '{column}' appears twice");
            else if (ReportColumns.Run.Any(c => c.Name == column) || ReportColumns.SummaryValues.Contains(column))
                v.Error($"summary.groupBy[{i}]", $"column '{column}' clashes with a summary column; it cannot be a group");
        }
        for (int i = 0; i < s.Reporters.Count; i++)
        {
            if (s.Reporters[i] is not JsonObject r || r["type"]?.GetValueKind() != System.Text.Json.JsonValueKind.String)
                v.Error($"summary.reporters[{i}]", "must be an object with a string \"type\"");
        }
    }

    private static void ValidateCategories(Collector v, CategoriesConfig c, IReadOnlyList<string> attributes)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < c.Entries.Count; i++)
        {
            CategoryConfig e = c.Entries[i];
            string path = $"categories.entries[{i}]";
            if (string.IsNullOrWhiteSpace(e.Name))
            {
                v.Error($"{path}.name", "must not be empty");
            }
            else if (!names.Add(e.Name))
            {
                v.Error($"{path}.name", $"category '{e.Name}' appears twice");
            }
            else if (ReportColumns.Standard.Any(col => col.Name == e.Name)
                     || ReportColumns.Run.Any(col => col.Name == e.Name)
                     || ReportColumns.SummaryValues.Contains(e.Name))
            {
                v.Error($"{path}.name", $"'{e.Name}' clashes with a standard column; it cannot be a category");
            }
            else if (attributes.Contains(e.Name, StringComparer.Ordinal))
            {
                v.Error($"{path}.name", $"'{e.Name}' is also a report attribute; the category value would overwrite it");
            }
            if (string.IsNullOrWhiteSpace(e.Attr))
                v.Error($"{path}.attr", "must name a parsed attribute");
            if (e.Regex is { Length: > 0 })
                CheckRegex(v, $"{path}.regex", e.Regex);
            for (int r = 0; r < (e.Rules?.Count ?? 0); r++)
            {
                CategoryRuleConfig rule = e.Rules![r];
                if (string.IsNullOrWhiteSpace(rule.Value))
                    v.Error($"{path}.rules[{r}].value", "must not be empty");
                if (string.IsNullOrEmpty(rule.Regex))
                    v.Error($"{path}.rules[{r}].regex", "must not be empty");
                else
                    CheckRegex(v, $"{path}.rules[{r}].regex", rule.Regex);
            }
            if (e.MaxLength is < 0 or > 512)
                v.Error($"{path}.maxLength", "must be 0-512 (0 means 128)");
        }
        for (int i = 0; i < c.Reporters.Count; i++)
        {
            if (c.Reporters[i] is not JsonObject r || r["type"]?.GetValueKind() != System.Text.Json.JsonValueKind.String)
                v.Error($"categories.reporters[{i}]", "must be an object with a string \"type\"");
        }
    }

    private static void ValidateRules(Collector v, RulesConfig rules)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        // Columns of the shared rule-row report: what each name is, so two rules cannot give one
        // column two meanings (a step time in one rule, a captured text in another).
        var columns = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ReportColumns.Column col in ReportColumns.Standard)
        {
            columns[col.Name] = "a standard column";
        }
        foreach (string col in ReportColumns.RuleRowValues)
        {
            columns[col] = "a rule row column";
        }
        int filters = 0;
        for (int i = 0; i < rules.Entries.Count; i++)
        {
            RuleConfig r = rules.Entries[i];
            string path = $"rules.entries[{i}]";
            if (!RuleName().IsMatch(r.Name))
                v.Error($"{path}.name", $"'{r.Name}' must be lower-case letters, digits, '_' and '-', at most 64, starting with a letter");
            else if (!names.Add(r.Name))
                v.Error($"{path}.name", $"rule '{r.Name}' appears twice");

            ValidateRuleBy(v, path, r.By);
            if (r.Within is not null && !RuleDuration.TryParse(r.Within, out _))
                v.Error($"{path}.within", $"'{r.Within}' is not a positive duration such as 500ms, 30s, 5m or 2h");
            if (r.MaxHits < 1) v.Error($"{path}.maxHits", "must be at least 1");

            filters += r.Steps.Count;
            ValidateRuleSteps(v, path, r);

            var stepNames = new HashSet<string>(StringComparer.Ordinal);
            for (int s = 0; s < r.Steps.Count; s++)
            {
                string step = r.StepName(s);
                if (!stepNames.Add(step)) continue; // Reported by ValidateRuleSteps.
                foreach (string suffix in ReportColumns.RuleStepSuffixes)
                {
                    string col = step + suffix;
                    if (columns.TryGetValue(col, out string? what) && what != "a step column")
                        v.Error($"{path}.steps[{s}].name", $"its column '{col}' clashes with {what}");
                    columns[col] = "a step column";
                }
            }
            var captured = new HashSet<string>(StringComparer.Ordinal);
            for (int k = 0; k < r.Capture.Count; k++)
            {
                RuleCaptureConfig cap = r.Capture[k];
                string cpath = $"{path}.capture[{k}]";
                if (!stepNames.Contains(cap.Step))
                    v.Error($"{cpath}.step", $"'{cap.Step}' is not a step of rule '{r.Name}'");
                if (string.IsNullOrWhiteSpace(cap.Attr))
                    v.Error($"{cpath}.attr", "must name a parsed attribute");
                string col = r.CaptureName(k);
                if (!AttributeName().IsMatch(col))
                    v.Error($"{cpath}.as", $"'{col}' must be 1-128 letters, digits, '_', '.' or '-'");
                else if (columns.TryGetValue(col, out string? what) && what != "a captured attribute")
                    v.Error($"{cpath}.as", $"column '{col}' clashes with {what}");
                else if (!captured.Add(col))
                    v.Error($"{cpath}.as", $"column '{col}' is captured twice by rule '{r.Name}'");
                else
                    columns[col] = "a captured attribute";
            }
        }
        if (filters > MaxRuleSteps)
            v.Error("rules.entries", $"has {filters} steps in all; fbmp allows at most {MaxRuleSteps} step filters per workflow");
        for (int i = 0; i < rules.RowReporters.Count; i++)
        {
            if (rules.RowReporters[i] is not JsonObject rep || rep["type"]?.GetValueKind() != JsonValueKind.String)
                v.Error($"rules.rowReporters[{i}]", "must be an object with a string \"type\"");
        }
        for (int i = 0; i < rules.SummaryReporters.Count; i++)
        {
            if (rules.SummaryReporters[i] is not JsonObject rep || rep["type"]?.GetValueKind() != JsonValueKind.String)
                v.Error($"rules.summaryReporters[{i}]", "must be an object with a string \"type\"");
        }
        if (rules.RowReporters.Count > 0 && rules.Entries.Count > 0 && !rules.Entries.Any(r => r.WritesRows))
            v.Warning("rules.rowReporters", "no rule writes rows (rows is false for every rule)");
    }

    /// <summary>The outcomes a rule's display may name; condition rules only have completed and open.</summary>
    private static readonly string[] RuleOutcomeNames = ["completed", "failed", "timeout", "abandoned", "open"];

    private static HashSet<string> PersonalFields(WorkflowConfig c) =>
        new(c.Dataset?.Fields.Where(f => f.Value.Role == FieldRole.Personal).Select(f => f.Key) ?? [], StringComparer.Ordinal);

    private static void ValidateRuleDisplays(Collector v, RulesConfig rules)
    {
        for (int i = 0; i < rules.Entries.Count; i++)
        {
            RuleConfig r = rules.Entries[i];
            if (r.Display is not { } d) continue;
            string path = $"rules.entries[{i}].display";
            var columns = new HashSet<string>(r.Capture.Select((_, k) => r.CaptureName(k)), StringComparer.Ordinal);
            ValidateDisplay(v, path, d, RuleOutcomeNames);
            // Rule rows hold the steps and the captures only: a field of the first line must be captured to be used.
            if (d.SplitBy is { } split && split != "terminal" && !columns.Contains(split))
                v.Error($"{path}.splitBy", $"'{split}' is not terminal or a captured column of rule '{r.Name}'; add it to capture");
            if (d.Impact is { } impact)
            {
                if (impact.LastYear) v.Error($"{path}.impact.lastYear", "is for condition rules only");
                foreach ((string name, string? col) in new[] { ("field", impact.Field), ("from", impact.From) })
                {
                    if (!string.IsNullOrEmpty(col) && !columns.Contains(col))
                        v.Error($"{path}.impact.{name}", $"'{col}' is not a captured column of rule '{r.Name}'; add it to capture");
                }
            }
            if (!r.WritesRows && (d.SplitBy is not null and not "terminal" || d.Impact is not null || d.Layout is RuleLayout.Periods or RuleLayout.Change || d.MinLength is not null))
                v.Error(path, "splitBy, impact, minLength and the layouts periods and change need the rule's rows (rows is false)");
        }
    }

    private static void ValidateDisplay(Collector v, string path, RuleDisplayConfig d, string[] outcomes)
    {
        Text($"{path}.question", d.Question, 120);
        Text($"{path}.caseOne", d.CaseOne, 40);
        Text($"{path}.caseMany", d.CaseMany, 40);
        foreach ((string outcome, RuleOutcomeDisplay o) in d.Outcomes)
        {
            if (!outcomes.Contains(outcome, StringComparer.Ordinal))
                v.Error($"{path}.outcomes.{outcome}", $"is not an outcome ({string.Join(", ", outcomes)})");
            Text($"{path}.outcomes.{outcome}.label", o.Label, 60);
        }
        if (d.MinLength is not null && !RuleDuration.TryParse(d.MinLength, out _))
            v.Error($"{path}.minLength", $"'{d.MinLength}' is not a positive duration such as 30s, 5m or 2h");
        if (d.Layout == RuleLayout.Change && d.Impact is not { Kind: RuleImpactKind.Change })
            v.Error($"{path}.layout", "change needs an impact of kind change");
        if (d.Layout == RuleLayout.Groups && d.SplitBy is null)
            v.Error($"{path}.layout", "groups needs splitBy");
        if (d.Impact is { } impact)
        {
            if (string.IsNullOrWhiteSpace(impact.Label)) v.Error($"{path}.impact.label", "must not be empty");
            if (string.IsNullOrWhiteSpace(impact.Field)) v.Error($"{path}.impact.field", "must not be empty");
            if (impact.Kind == RuleImpactKind.Change && string.IsNullOrWhiteSpace(impact.From))
                v.Error($"{path}.impact.from", "kind change needs the column with the earlier number");
            if (impact.Kind == RuleImpactKind.Sum && impact.From is not null)
                v.Error($"{path}.impact.from", "is for kind change only");
        }

        void Text(string at, string? value, int max)
        {
            if (value is null) return;
            if (string.IsNullOrWhiteSpace(value)) v.Error(at, "must not be empty");
            else if (value.Length > max) v.Error(at, $"must be at most {max} characters");
        }
    }

    /// <summary>The most condition rules of one workflow: each is a query over the stored rows.</summary>
    public const int MaxConditions = 50;

    private static void ValidateConditions(Collector v, WorkflowConfig c, RulesConfig rules)
    {
        if (rules.Conditions.Count == 0) return;
        if (rules.Conditions.Count > MaxConditions) v.Error("rules.conditions", $"has {rules.Conditions.Count}; at most {MaxConditions}");
        HashSet<string> personal = PersonalFields(c);
        var names = new HashSet<string>(rules.Entries.Select(r => r.Name), StringComparer.Ordinal);
        // The fields fbmcp-c has: those the rows carry.
        var stored = new HashSet<string>(StringComparer.Ordinal);
        if (c.Report["attributes"] is JsonArray attributes)
        {
            foreach (JsonNode? a in attributes)
            {
                if (a?.GetValueKind() == JsonValueKind.String) stored.Add(a.GetValue<string>());
            }
        }
        foreach (string name in c.Categories.Entries.Select(e => e.Name)) stored.Add(name);
        foreach (string name in (c.Derive ?? []).Select(e => e.Name)) stored.Add(name);

        for (int i = 0; i < rules.Conditions.Count; i++)
        {
            ConditionRuleConfig r = rules.Conditions[i];
            string path = $"rules.conditions[{i}]";
            if (!RuleName().IsMatch(r.Name))
                v.Error($"{path}.name", $"'{r.Name}' must be lower-case letters, digits, '_' and '-', at most 64, starting with a letter");
            else if (!names.Add(r.Name))
                v.Error($"{path}.name", $"rule '{r.Name}' appears twice");
            if (r.Agg != ConditionAgg.Count && string.IsNullOrWhiteSpace(r.Field))
                v.Error($"{path}.field", "must name the numeric field to watch (only agg count needs none)");
            Field($"{path}.field", r.Field, allowSource: false);
            Field($"{path}.by", r.By, allowSource: true);
            foreach (string f in r.Where.Keys) Field($"{path}.where.{f}", f, allowSource: true);
            if (r.Weekdays.Count > 0 && r.Bucket == ConditionBucket.Month)
                v.Error($"{path}.weekdays", "needs bucket hour or day");
            if (r.UsualDays is < 2 or > 366) v.Error($"{path}.usualDays", "must be 2-366");
            if (r.MinBuckets is < 1 or > 10_000) v.Error($"{path}.minBuckets", "must be 1-10000");
            Limit($"{path}.start", r.Start, r);
            if (r.End is { } end)
            {
                Limit($"{path}.end", end, r);
                if (end.Op == r.Start.Op) v.Error($"{path}.end.op", "must be the other side of start.op: a case that starts below a limit ends above one");
                else if (end.CompareTo == r.Start.CompareTo && (r.Start.Op == ConditionOp.Below ? end.Value < r.Start.Value : end.Value > r.Start.Value))
                    v.Error($"{path}.end.value", "the end limit lies on the wrong side of the start limit, so a case would end where it starts");
            }
            if (r.Display is { } d)
            {
                ValidateDisplay(v, $"{path}.display", d, ["completed", "open"]);
                if (d.SplitBy is not null) v.Error($"{path}.display.splitBy", "condition rules are split by their 'by' field");
                if (d.Layout == RuleLayout.Change || d.Impact?.Kind == RuleImpactKind.Change)
                    v.Error($"{path}.display.layout", "before and after is for event rules");
                Field($"{path}.display.impact.field", d.Impact?.Field, allowSource: false);
            }
        }

        void Field(string at, string? field, bool allowSource)
        {
            if (string.IsNullOrWhiteSpace(field) || (allowSource && field == "@source")) return;
            if (personal.Contains(field)) v.Error(at, $"'{field}' is personal");
            else if (!stored.Contains(field)) v.Error(at, $"'{field}' is not stored: put it in report.attributes, categories or derive");
        }

        void Limit(string at, ConditionLimit limit, ConditionRuleConfig r)
        {
            if (!double.IsFinite(limit.Value)) v.Error($"{at}.value", "must be a number");
            if (limit.CompareTo != ConditionBase.Fixed && limit.Value <= 0)
                v.Error($"{at}.value", "is a factor of the usual value and must be above 0");
            if (limit.CompareTo == ConditionBase.Usual && r.Bucket == ConditionBucket.Month)
                v.Error($"{at}.compareTo", "usual needs bucket hour or day; months compare with lastYear or a fixed number");
        }
    }

    /// <summary>Step filters a workflow may have in all: one fbmp tag each (fbmp's kMaxTags).</summary>
    public const int MaxRuleSteps = 63;

    private static void ValidateRuleBy(Collector v, string path, IReadOnlyList<string> by)
    {
        if (by.Count == 0) v.Error($"{path}.by", "must list at least one key");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < by.Count; i++)
        {
            string key = by[i];
            bool attr = key.StartsWith("attrs.", StringComparison.Ordinal) && key.Length > "attrs.".Length;
            if (!attr && key is not ("terminal" or "archive" or "file"))
                v.Error($"{path}.by[{i}]", $"'{key}' is not a key (terminal, archive, file, attrs.<key>)");
            else if (!seen.Add(key))
                v.Error($"{path}.by[{i}]", $"'{key}' appears twice");
        }
    }

    private static void ValidateRuleSteps(Collector v, string path, RuleConfig r)
    {
        int n = r.Steps.Count;
        int required = r.Steps.Count(s => s.Mode == RuleStepMode.Required);
        switch (r.Kind)
        {
            case RuleKind.Duration when required != 2:
                v.Error($"{path}.steps", "a duration rule has exactly 2 required steps (a start and an end)");
                break;
            case RuleKind.Sequence when n is < 2 or > 32:
                v.Error($"{path}.steps", "a sequence rule has 2-32 steps");
                break;
            case RuleKind.Sequence when required < 2:
                v.Error($"{path}.steps", "a sequence rule has at least 2 required steps");
                break;
        }
        if (n > 0 && (r.Steps[0].Mode != RuleStepMode.Required || r.Steps[^1].Mode != RuleStepMode.Required))
            v.Error($"{path}.steps", "the first and the last step must be required");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int s = 0; s < n; s++)
        {
            RuleStepConfig step = r.Steps[s];
            string spath = $"{path}.steps[{s}]";
            if (step.Name is not null && !RuleName().IsMatch(step.Name))
                v.Error($"{spath}.name", $"'{step.Name}' must be lower-case letters, digits, '_' and '-', at most 64, starting with a letter");
            else if (!seen.Add(r.StepName(s)))
                v.Error($"{spath}.name", $"step '{r.StepName(s)}' appears twice");
            ValidateFilter(v, $"{spath}.filter", step.Filter);
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9_-]{0,63}$")]
    private static partial Regex RuleName();

    private static void CheckRegex(Collector v, string path, string pattern)
    {
        try
        {
            _ = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException ex)
        {
            v.Error(path, $"is not a valid regex: {ex.Message}");
        }
    }

    private static string SourceName(TerminalSource s) =>
        JsonNamingPolicy.CamelCase.ConvertName(s.ToString());

    private static void CheckNativePath(Collector v, LoadedConfig<InstanceConfig> loaded, string path, string? value)
    {
        if (value is null) return;
        string full = loaded.ResolvePath(value);
        if (!File.Exists(full) && !Directory.Exists(full)) v.Error(path, $"'{value}' does not exist");
    }

    private static void Secret(Collector v, string path, string value)
    {
        if (!EnvReferences.HasReference(value))
            v.Warning(path, "is written in clear text; use ${env:NAME} so the secret stays out of the file and the audit trail");
    }

    private static void NonNegative(Collector v, string path, int value)
    {
        if (value < 0) v.Error(path, "must not be negative");
    }

    private static void Percent(Collector v, string path, int value)
    {
        if (value is < 0 or > 100) v.Error(path, "must be 0-100");
    }

    private static string Name(ExtractStrategy s) => s.ToString().ToLowerInvariant();
    private static string Name(ArchiveKind k) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(k.ToString());

    private sealed class Collector(string source)
    {
        public List<ConfigIssue> Issues { get; } = [];

        public void Error(string path, string message) => Issues.Add(ConfigIssue.Error(source, path, message));

        public void Warning(string path, string message) => Issues.Add(ConfigIssue.Warning(source, path, message));
    }
}
