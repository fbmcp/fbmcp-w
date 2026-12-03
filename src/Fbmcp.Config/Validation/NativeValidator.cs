// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbmcp.Native.Fbme;
using Fbmcp.Native.Fbmp;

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

        try
        {
            using var fbme = new FbmeContext(NativeMapping.ToFbmeContextOptions(w.Extract.Context), fbmeLicensePath);
        }
        catch (FbmeException ex)
        {
            issues.Add(ConfigIssue.Error(src, "extract.context", ex.Message));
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
            ValidateParse(src, w.Parse, issues, fbmpLicensePath);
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

    private static void ValidateParse(string src, ParseConfig p, List<ConfigIssue> issues, string? fbmpLicensePath)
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

        try
        {
            using var ctx = new FbmpContext(NativeMapping.ToFbmpContextOptions(p.Context), fbmpLicensePath);
            using var session = new FbmpSession(ctx, p.Parser, p.Settings, filter, NativeMapping.ToFbmpSessionOptions(p.Options));
        }
        catch (FbmpException ex)
        {
            issues.Add(ConfigIssue.Error(src, "parse.settings", $"fbmp rejects the '{p.Parser}' parser settings: {ex.Message}"));
        }
        finally
        {
            filter?.Dispose();
        }
    }
}
