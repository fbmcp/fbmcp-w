// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Loading;
using Fbmcp.Config.Model;

namespace Fbmcp.Config.Validation;

/// <summary>Checks of workflow sources and of the instance's source settings (docs/features/sources.md).</summary>
public static partial class ConfigValidator
{
    /// <summary>The database drivers fbmcp-w accepts. fbmq may have more; these are the ones it was tested with.</summary>
    public static IReadOnlyList<string> DbDrivers { get; } = ["duckdb", "mysql", "postgres", "sqlite", "sqlserver"];

    private const int MaxApiPageMb = 256;

    private static void ValidateSourceSettings(Collector v, InstanceConfig c, InstanceConfig r)
    {
        CheckHosts(v, "runtime.allowedApiHosts", r.Runtime.AllowedApiHosts);
        CheckHosts(v, "runtime.allowedHttpApiHosts", r.Runtime.AllowedHttpApiHosts);
        CheckHosts(v, "runtime.allowedConnections", r.Runtime.AllowedConnections, allowPaths: true);
        CheckHosts(v, "runtime.noProxyHosts", r.Runtime.NoProxyHosts);
        ValidatePlugs(v, r.Runtime.Plugs);
        for (int i = 0; i < r.Runtime.AllowedHttpApiHosts.Count; i++)
        {
            string h = r.Runtime.AllowedHttpApiHosts[i];
            if (!r.Runtime.AllowedApiHosts.Contains(h, StringComparer.OrdinalIgnoreCase))
                v.Error($"runtime.allowedHttpApiHosts[{i}]", $"'{h}' must be in runtime.allowedApiHosts too");
        }
        if (r.Runtime.HttpsProxy is { Length: > 0 } proxy)
        {
            if (!ProxyUrlOk(proxy))
                v.Error("runtime.httpsProxy", "must be http://host:port or https://host:port, with no credentials, path or query");
        }
        else
        {
            if (c.Runtime.HttpsProxyAuthorization is { Length: > 0 })
                v.Error("runtime.httpsProxyAuthorization", "needs runtime.httpsProxy");
            if (r.Runtime.NoProxyHosts.Count > 0)
                v.Warning("runtime.noProxyHosts", "is used only with runtime.httpsProxy");
        }
        // The value as written: a secret in the file would be copied into backups and diffs.
        if (c.Runtime.HttpsProxyAuthorization is { Length: > 0 } auth && !IsEnvReference(auth))
            v.Error("runtime.httpsProxyAuthorization", "must be ${env:NAME}, never the value itself");
    }

    private static void ValidatePlugs(Collector v, IReadOnlyList<PlugConfig> plugs)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < plugs.Count; i++)
        {
            PlugConfig p = plugs[i];
            string at = $"runtime.plugs[{i}]";
            if (!PlugName().IsMatch(p.Name)) v.Error($"{at}.name", "must be 1-64 small letters, digits or '-', starting with a letter");
            else if (!names.Add(p.Name)) v.Error($"{at}.name", $"'{p.Name}' is listed twice");
            if (!Path.IsPathFullyQualified(p.Path)) v.Error($"{at}.path", "must be a full path");
            else if (!File.Exists(p.Path)) v.Warning($"{at}.path", $"'{p.Path}' does not exist");
            if (p.AllowedHosts.Count == 0) v.Error($"{at}.allowedHosts", "must list at least one host");
            CheckHosts(v, $"{at}.allowedHosts", p.AllowedHosts);
            if (p.TimeoutSec is < 1 or > 86400) v.Error($"{at}.timeoutSec", "must be 1-86400");
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z][a-z0-9-]{0,63}$")]
    private static partial System.Text.RegularExpressions.Regex PlugName();

    private static void ValidatePlug(Collector v, WorkflowConfig c, PlugSourceConfig p)
    {
        if (!PlugName().IsMatch(p.Name)) v.Error("source.plug.name", "must be 1-64 small letters, digits or '-', starting with a letter");
        foreach (string name in p.Settings.Keys.Where(string.IsNullOrWhiteSpace))
            v.Error("source.plug.settings", "has an empty name");
        if (c.Parse.Parser != "csv") v.Error("parse.parser", "must be csv with a plug: a plug hands over CSV files");
    }

    private static void ValidateSource(Collector v, WorkflowConfig c, SourceConfig s)
    {
        if (s.Terminal.Length is < 1 or > 128 || string.IsNullOrWhiteSpace(s.Terminal))
            v.Error("source.terminal", "must be 1-128 characters");
        if (s.Schedule is { } schedule && schedule.IntervalSec is null == schedule.DayOfMonth is null)
            v.Error("source.schedule", "needs either intervalSec or dayOfMonth");
        if (s.Schedule is { DayOfMonth: < 1 or > 28 })
            v.Error("source.schedule.dayOfMonth", "must be 1 to 28, a day that every month has");
        if (s.Schedule is { IntervalSec: < 60 })
            v.Error("source.schedule.intervalSec", "must be at least 60");
        // What a source does not use.
        if (c.Parse.DecimalComma()) v.Error("parse.decimal", "is not used with a source: its numbers come with a decimal point");
        if (c.Parse.Plugins.Count > 0) v.Error("parse.plugins", "is not used with a source: records are not parsed from text");
        if (c.Terminal.Source != TerminalSource.None) v.Error("terminal.source", "must be none with a source; the terminal is source.terminal");

        switch (s.Kind)
        {
            case SourceKind.Api:
                if (s.Db is not null) v.Error("source.db", "is used only by kind db");
                if (s.Plug is not null) v.Error("source.plug", "is used only by kind plug");
                if (s.Api is null)
                {
                    v.Error("source.api", "is required by kind api");
                    return;
                }
                ValidateApi(v, s.Api);
                break;
            case SourceKind.Plug:
                if (s.Api is not null) v.Error("source.api", "is used only by kind api");
                if (s.Db is not null) v.Error("source.db", "is used only by kind db");
                if (s.Plug is null)
                {
                    v.Error("source.plug", "is required by kind plug");
                    return;
                }
                ValidatePlug(v, c, s.Plug);
                break;
            default:
                if (s.Api is not null) v.Error("source.api", "is used only by kind api");
                if (s.Plug is not null) v.Error("source.plug", "is used only by kind plug");
                if (s.Db is null)
                {
                    v.Error("source.db", "is required by kind db");
                    return;
                }
                ValidateDb(v, s.Db);
                break;
        }
    }

    private static void ValidateApi(Collector v, ApiSourceConfig a)
    {
        if (!Uri.TryCreate(a.Url, UriKind.Absolute, out Uri? url) || url.Scheme is not ("https" or "http"))
            v.Error("source.api.url", "must be an absolute https or http URL");
        else
        {
            if (url.UserInfo.Length > 0) v.Error("source.api.url", "must not hold a user or password; use headers");
            if (url.Fragment.Length > 0) v.Error("source.api.url", "must not have a fragment");
        }
        foreach ((string name, string value) in a.Headers)
        {
            if (name.Length == 0 || name.Any(ch => ch <= ' ' || ch >= 127 || ch == ':'))
                v.Error($"source.api.headers.{name}", "is not a valid header name");
            else if (name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) || name.Equals("Host", StringComparison.OrdinalIgnoreCase))
                v.Error($"source.api.headers.{name}", "may not be set by a workflow");
            if (value.Contains('\r') || value.Contains('\n'))
                v.Error($"source.api.headers.{name}", "must not hold a line break");
        }
        foreach (string name in a.Query.Keys.Where(k => k.Length == 0))
            v.Error("source.api.query", "has an empty parameter name");
        if (a.Records is { Length: > 0 } rec)
        {
            if (!rec.StartsWith('/')) v.Error("source.api.records", "must be a JSON pointer starting with '/'");
            if (a.Format == ApiFormat.Ndjson) v.Warning("source.api.records", "is not used with format ndjson");
        }
        foreach ((string name, string pointer) in a.Fields)
        {
            if (string.IsNullOrWhiteSpace(name)) v.Error("source.api.fields", "has an empty name");
            if (!pointer.StartsWith('/')) v.Error($"source.api.fields.{name}", "must be a JSON pointer starting with '/'");
        }

        ApiPagingConfig p = a.Paging;
        if (p.Kind is ApiPagingKind.PageNumber or ApiPagingKind.Offset or ApiPagingKind.NextToken && string.IsNullOrEmpty(p.Param))
            v.Error("source.api.paging.param", $"is required by paging {Name(p.Kind)}");
        if (p.Kind is ApiPagingKind.NextToken or ApiPagingKind.NextUrl && p.TokenPointer is not { Length: > 0 })
            v.Error("source.api.paging.tokenPointer", $"is required by paging {Name(p.Kind)}");
        if (p.TokenPointer is { Length: > 0 } tp && !tp.StartsWith('/'))
            v.Error("source.api.paging.tokenPointer", "must be a JSON pointer starting with '/'");
        if (p.Size < 0) v.Error("source.api.paging.size", "must not be negative");
        if (p.SizeParam is { Length: > 0 } && p.Size == 0) v.Error("source.api.paging.size", "is required by sizeParam");
        if (p.Kind == ApiPagingKind.Offset && p.Size == 0)
            v.Error("source.api.paging.size", "is required by paging offset: the offset grows by it");

        if (a.TimeOffsetMinutes is < -1440 or > 1440) v.Error("source.api.timeOffsetMinutes", "must be -1440 to 1440");
        if (a.CursorField is { Length: > 0 } && a.IdField is not { Length: > 0 })
            v.Error("source.api.idField", "is required with cursorField, so records at the last cursor value are not read twice");
        if (a.CursorParam is { Length: > 0 } && a.CursorField is not { Length: > 0 })
            v.Error("source.api.cursorParam", "needs cursorField");
        if (a.Limits.MaxPageMb > MaxApiPageMb) v.Error("source.api.limits.maxPageMb", $"must be at most {MaxApiPageMb}");
    }

    private static bool StartsWithWith(string query)
    {
        ReadOnlySpan<char> s = query.AsSpan();
        while (true)
        {
            s = s.TrimStart();
            if (s.StartsWith("--", StringComparison.Ordinal))
            {
                int nl = s.IndexOf('\n');
                s = nl < 0 ? [] : s[(nl + 1)..];
            }
            else if (s.StartsWith("/*", StringComparison.Ordinal))
            {
                int end = s.IndexOf("*/", StringComparison.Ordinal);
                s = end < 0 ? [] : s[(end + 2)..];
            }
            else
            {
                break;
            }
        }
        return s.StartsWith("WITH", StringComparison.OrdinalIgnoreCase) && (s.Length == 4 || !(char.IsLetterOrDigit(s[4]) || s[4] == '_'));
    }

    private static void ValidateDb(Collector v, DbSourceConfig d)
    {
        if (!DbDrivers.Contains(d.Driver)) v.Error("source.db.driver", $"must be one of: {string.Join(", ", DbDrivers)}");
        if (string.IsNullOrWhiteSpace(d.Connection)) v.Error("source.db.connection", "is required");
        bool table = d.Table is { Length: > 0 }, query = d.Query is { Length: > 0 };
        if (table == query) v.Error("source.db", "needs exactly one of table and query");
        if (!table && d.Columns.Count > 0) v.Error("source.db.columns", "is used only with table");
        // fbmq wraps a query in a derived table, and SQL Server takes no WITH inside one.
        if (d.Driver == "sqlserver" && query && StartsWithWith(d.Query!))
            v.Error("source.db.query", "a SQL Server query cannot start with WITH: use a view, or a subquery");
        if (d.TimeOffsetMinutes is < -1440 or > 1440) v.Error("source.db.timeOffsetMinutes", "must be -1440 to 1440");
    }

    private static void CheckHosts(Collector v, string path, IReadOnlyList<string> hosts, bool allowPaths = false)
    {
        for (int i = 0; i < hosts.Count; i++)
        {
            bool ok = HostEntry.TryParse(hosts[i], out _) || (allowPaths && Path.IsPathFullyQualified(hosts[i]));
            if (!ok) v.Error($"{path}[{i}]", $"'{hosts[i]}' must be host, host:port, [ipv6] or [ipv6]:port{(allowPaths ? ", or a socket folder" : "")}");
        }
    }

    /// <summary>An http(s) URL of a host and port only.</summary>
    internal static bool ProxyUrlOk(string proxy) =>
        Uri.TryCreate(proxy, UriKind.Absolute, out Uri? u) && u.Scheme is "http" or "https" && u.UserInfo.Length == 0
        && u.AbsolutePath == "/" && u.Query.Length == 0 && u.Fragment.Length == 0 && !proxy.TrimEnd('/').EndsWith('?');

    /// <summary>True when the whole value is one ${env:NAME} reference.</summary>
    internal static bool IsEnvReference(string value) =>
        EnvReferences.Find(new System.Text.Json.Nodes.JsonObject { ["v"] = value }).Count == 1
        && value.StartsWith("${env:", StringComparison.Ordinal) && value.EndsWith('}') && value.IndexOf('}') == value.Length - 1;

    private static string Name(ApiPagingKind k) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(k.ToString());
}
