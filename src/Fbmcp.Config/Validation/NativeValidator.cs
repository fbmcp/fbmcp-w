// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbme;
using Fbmp;

namespace Fbmcp.Config.Validation;

/// <summary>
/// Checks a workflow by asking the native libraries: they build the fbme context, the fbmp
/// session with its filter, and the fbmdr context, exactly as a run would. Load the native
/// libraries first (<see cref="Fbmcp.Native.NativeLibraries.Initialize"/>).
/// </summary>
public static class NativeValidator
{
    public static IReadOnlyList<ConfigIssue> ValidateWorkflow(
        LoadedConfig<WorkflowConfig> loaded,
        string? fbmeLicensePath = null,
        string? fbmpLicensePath = null)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var issues = new List<ConfigIssue>();
        if (loaded.Resolved is not { } w || loaded.HasErrors)
        {
            return issues;
        }
        string src = loaded.Source;

        // Plain files and workbooks never reach fbme.
        if (w.Extract.Kind.IsArchive())
        {
            try
            {
                using var fbme = new FbmeContext(NativeMapping.ToFbmeContextOptions(w.Extract.Context), fbmeLicensePath);
            }
            catch (FbmeException ex)
            {
                issues.Add(ConfigIssue.Error(src, "extract.context", ex.Message));
            }
        }

        var plugins = new List<FbmpPluginRegistry.Use>();
        try
        {
            for (int i = 0; i < w.Parse.Plugins.Count; i++)
            {
                try
                {
                    plugins.Add(FbmpPluginRegistry.Acquire(loaded.ResolvePath(w.Parse.Plugins[i])));
                }
                catch (FbmpException ex)
                {
                    issues.Add(ConfigIssue.Error(src, $"parse.plugins[{i}]", ex.Message));
                }
            }
            ValidateParse(src, w.Parse with { Settings = NativeMapping.ParserSettings(w.Extract, w.Parse) }, w.Rules, issues,
                fbmpLicensePath);
        }
        finally
        {
            foreach (FbmpPluginRegistry.Use p in plugins)
            {
                p.Dispose();
            }
        }

        try
        {
            using var fbmdr = Fbmdr.FbmdrContext.FromConfig(NativeMapping.ToFbmdrConfig(w.Report, loaded.ResolvePath));
            var known = fbmdr.ReporterTypes.ToHashSet(StringComparer.Ordinal);
            if (w.Report["reporters"] is System.Text.Json.Nodes.JsonArray reporters)
            {
                for (int i = 0; i < reporters.Count; i++)
                {
                    string? type = reporters[i]?["type"]?.ToString();
                    if (type is not null && !known.Contains(type))
                        issues.Add(ConfigIssue.Error(src, $"report.reporters[{i}].type",
                            $"fbmdr has no reporter '{type}' (known: {string.Join(", ", known.Order(StringComparer.Ordinal))})"));
                }
            }
        }
        catch (Fbmdr.FbmdrException ex)
        {
            issues.Add(ConfigIssue.Error(src, "report", ex.Message));
        }

        if (ReportColumns.SummaryFbmdrConfig(w, loaded.ResolvePath) is { } summary)
        {
            try
            {
                using var fbmdr = Fbmdr.FbmdrContext.FromConfig(summary);
                var known = fbmdr.ReporterTypes.ToHashSet(StringComparer.Ordinal);
                for (int i = 0; i < w.Summary.Reporters.Count; i++)
                {
                    string? type = w.Summary.Reporters[i]?["type"]?.ToString();
                    if (type is not null && !known.Contains(type))
                        issues.Add(ConfigIssue.Error(src, $"summary.reporters[{i}].type",
                            $"fbmdr has no reporter '{type}' (known: {string.Join(", ", known.Order(StringComparer.Ordinal))})"));
                }
            }
            catch (Fbmdr.FbmdrException ex)
            {
                issues.Add(ConfigIssue.Error(src, "summary", ex.Message));
            }
        }
        return issues;
    }

    /// <summary>
    /// fbmp's parser registry is process-wide (docs/features/native-interop.md), so two workflows must not
    /// bring different plugins that add the same parser name.
    /// </summary>
    public static IReadOnlyList<ConfigIssue> ValidatePluginConflicts(IEnumerable<LoadedConfig<WorkflowConfig>> workflows)
    {
        ArgumentNullException.ThrowIfNull(workflows);
        var issues = new List<ConfigIssue>();
        var owners = new Dictionary<string, (string File, string Source)>(StringComparer.Ordinal);
        foreach (LoadedConfig<WorkflowConfig> wf in workflows)
        {
            if (wf.Resolved is not { } w) continue;
            for (int i = 0; i < w.Parse.Plugins.Count; i++)
            {
                string file = wf.ResolvePath(w.Parse.Plugins[i]);
                IReadOnlyList<string> names;
                try
                {
                    using FbmpPluginRegistry.Use p = FbmpPluginRegistry.Acquire(file);
                    names = p.ParserNames;
                }
                catch (FbmpException)
                {
                    continue; // Reported by ValidateWorkflow.
                }
                foreach (string name in names)
                {
                    if (owners.TryGetValue(name, out var owner) && owner.File != file)
                        issues.Add(ConfigIssue.Error(wf.Source, $"parse.plugins[{i}]",
                            $"adds parser '{name}', which '{owner.File}' (used by {owner.Source}) also adds"));
                    else
                        owners[name] = (file, wf.Source);
                }
            }
        }
        return issues;
    }

    private static void ValidateParse(string src, ParseConfig p, RulesConfig? rules, List<ConfigIssue> issues, string? fbmpLicensePath)
    {
        if (!FbmpSession.ParserExists(p.Parser))
        {
            issues.Add(ConfigIssue.Error(src, "parse.parser", $"fbmp has no parser '{p.Parser}'"));
            return;
        }

        FbmpFilter? filter = null;
        try
        {
            filter = NativeMapping.CompileFilter(p.Filter);
        }
        catch (FbmpException ex)
        {
            issues.Add(ConfigIssue.Error(src, "parse.filter", ex.Message));
            return;
        }

        if (rules is { } && rules.Entries.Sum(e => e.Steps.Count) > ConfigValidator.MaxRuleSteps)
        {
            filter?.Dispose();
            return; // Reported by ValidateWorkflow.
        }

        RuleTags? tags = null;
        FbmpContext? ctx = null;
        try
        {
            tags = NativeMapping.CompileRuleTags(rules);
            ctx = new FbmpContext(NativeMapping.ToFbmpContextOptions(p.Context), fbmpLicensePath);
            try
            {
                using var session = new FbmpSession(ctx, p.Parser, p.Settings, filter, NativeMapping.ToFbmpSessionOptions(p.Options), tags.Filters);
            }
            catch (FbmpException) when (tags.Filters is not null && StepErrors(src, ctx, p, rules!, issues))
            {
                // A step filter fbmp rejects (a bad regex, say), reported at its step.
            }
        }
        catch (Exception ex) when (ex is FbmpException or ArgumentException)
        {
            issues.Add(ConfigIssue.Error(src, ex is ArgumentException ? "rules" : "parse.settings",
                ex is ArgumentException ? ex.Message : $"fbmp rejects the '{p.Parser}' parser settings: {ex.Message}"));
        }
        finally
        {
            filter?.Dispose();
            tags?.Dispose();
            ctx?.Dispose();
        }
    }

    /// <summary>
    /// Tries each step filter alone as a session's filter and reports those fbmp rejects. False when none fails, so
    /// the error was not a step's.
    /// </summary>
    private static bool StepErrors(string src, FbmpContext ctx, ParseConfig p, RulesConfig rules, List<ConfigIssue> issues)
    {
        bool found = false;
        for (int r = 0; r < rules.Entries.Count; r++)
        {
            for (int s = 0; s < rules.Entries[r].Steps.Count; s++)
            {
                string path = $"rules.entries[{r}].steps[{s}].filter";
                try
                {
                    using FbmpFilter step = NativeMapping.CompileFilter(rules.Entries[r].Steps[s].Filter)!;
                    using var session = new FbmpSession(ctx, p.Parser, p.Settings, step, NativeMapping.ToFbmpSessionOptions(p.Options));
                }
                catch (Exception ex) when (ex is FbmpException or ArgumentException)
                {
                    issues.Add(ConfigIssue.Error(src, path, $"fbmp rejects the step filter: {ex.Message}"));
                    found = true;
                }
            }
        }
        return found;
    }
}
