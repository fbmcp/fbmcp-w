// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using Fbma;
using Fbmcp.Config.Model;
using Fbmcp.Config.Validation;
using Fbmq;

namespace Fbmcp.Config.Native;

/// <summary>Workflow sources to fbma and fbmq (docs/features/sources.md).</summary>
public static partial class NativeMapping
{
    private static readonly FilterOps<FbmaFilter> FbmaOps = new(
        FbmaFilter.All, FbmaFilter.None, FbmaFilter.TimeRange,
        (op, value, ci) => FbmaFilter.Text((FbmaTextOp)op, value, ci),
        (key, op, value, ci) => FbmaFilter.Attribute(key, (FbmaTextOp)op, value, ci),
        FbmaFilter.Regex, FbmaFilter.And, FbmaFilter.Or, FbmaFilter.Not);

    private static readonly FilterOps<FbmqFilter> FbmqOps = new(
        FbmqFilter.All, FbmqFilter.None, FbmqFilter.TimeRange,
        (op, value, ci) => FbmqFilter.Text((FbmqTextOp)op, value, ci),
        (key, op, value, ci) => FbmqFilter.Attribute(key, (FbmqTextOp)op, value, ci),
        FbmqFilter.Regex, FbmqFilter.And, FbmqFilter.Or, FbmqFilter.Not);

    /// <summary>parse.filter for fbma. Null keeps every record. The caller disposes the result.</summary>
    public static FbmaFilter? CompileFbmaFilter(FilterNode? node) => node is null ? null : Compile(node, FbmaOps);

    /// <summary>parse.filter for fbmq. Null keeps every row. The caller disposes the result.</summary>
    public static FbmqFilter? CompileFbmqFilter(FilterNode? node) => node is null ? null : Compile(node, FbmqOps);

    /// <summary>The rule steps as fbma tags, in the order of <see cref="CompileRuleTags"/>.</summary>
    public static RuleTags<FbmaFilter> CompileFbmaRuleTags(RulesConfig? rules) => CompileTags(rules, FbmaOps);

    /// <summary>The rule steps as fbmq tags, in the order of <see cref="CompileRuleTags"/>.</summary>
    public static RuleTags<FbmqFilter> CompileFbmqRuleTags(RulesConfig? rules) => CompileTags(rules, FbmqOps);

    private static RuleTags<T> CompileTags<T>(RulesConfig? rules, FilterOps<T> ops) where T : class, IDisposable
    {
        var tags = new RuleTags<T>();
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
                    tags.Add(Compile(rules.Entries[r].Steps[s].Filter, ops), r, s);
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

    /// <summary>
    /// The fbma source of a resolved API source. fbma may request the URL's own host and port only; the policy has
    /// checked them against the instance. The proxy comes from the instance, never from the workflow.
    /// </summary>
    public static FbmaSource ToFbmaSource(ApiSourceConfig a, RuntimeConfig runtime, Func<string, string> resolvePath)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(resolvePath);
        var url = new Uri(a.Url, UriKind.Absolute);
        string host = $"{url.Host}:{url.Port.ToString(CultureInfo.InvariantCulture)}";
        bool proxied = runtime.HttpsProxy is { Length: > 0 } && !HostEntry.AnyMatches(runtime.NoProxyHosts, url.Host, url.Port);
        return new FbmaSource
        {
            Url = a.Url,
            Query = [.. a.Query.Select(kv => new FbmaNameValue(kv.Key, kv.Value))],
            Headers = [.. a.Headers.Select(kv => new FbmaNameValue(kv.Key, kv.Value))],
            AllowedHosts = [host],
            HttpHosts = url.Scheme == Uri.UriSchemeHttp ? [host] : [],
            CaFile = a.CaFile is { Length: > 0 } ca ? resolvePath(ca) : null,
            Proxy = proxied ? runtime.HttpsProxy : null,
            ProxyAuthorization = proxied && runtime.HttpsProxyAuthorization is { Length: > 0 } auth ? auth : null,
            Format = a.Format == ApiFormat.Ndjson ? FbmaFormat.Ndjson : FbmaFormat.Json,
            Records = a.Records is { Length: > 0 } rec ? rec : null,
            Paging = (FbmaPaging)(int)a.Paging.Kind,
            PagingParam = a.Paging.Param,
            PagingFirst = a.Paging.First,
            PagingSizeParam = a.Paging.SizeParam,
            PagingSize = a.Paging.Size,
            PagingTokenPointer = a.Paging.TokenPointer,
            Fields = [.. a.Fields.Select(kv => new FbmaNameValue(kv.Key, kv.Value))],
            TimeField = a.TimeField,
            TimeUnit = (FbmaTimeUnit)(int)a.TimeUnit,
            TimeOffsetMinutes = a.TimeOffsetMinutes,
            CursorField = a.CursorField,
            IdField = a.IdField,
            CursorParam = a.CursorParam,
        };
    }

    /// <summary>fbma's limits; zero keeps fbma's default.</summary>
    public static FbmaLimits ToFbmaLimits(ApiLimitsConfig l)
    {
        ArgumentNullException.ThrowIfNull(l);
        return new FbmaLimits
        {
            MaxPages = l.MaxPages == 0 ? null : l.MaxPages,
            MaxPageBytes = l.MaxPageMb == 0 ? null : l.MaxPageMb * Mb,
            MaxRecords = l.MaxRecords == 0 ? null : l.MaxRecords,
            ConnectTimeoutMs = l.ConnectTimeoutMs == 0 ? null : l.ConnectTimeoutMs,
            RequestTimeoutMs = l.RequestTimeoutMs == 0 ? null : l.RequestTimeoutMs,
            MaxTries = l.MaxTries == 0 ? null : l.MaxTries,
            MaxRetryWaitMs = l.MaxRetryWaitMs == 0 ? null : l.MaxRetryWaitMs,
        };
    }

    /// <summary>The fbmq source of a resolved database source. A SQLite file is relative to the workflow file.</summary>
    public static FbmqSource ToFbmqSource(DbSourceConfig d, Func<string, string> resolvePath)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(resolvePath);
        return new FbmqSource
        {
            Driver = d.Driver,
            Connection = d.Driver is "sqlite" or "duckdb" ? resolvePath(d.Connection) : d.Connection,
            Table = d.Table is { Length: > 0 } t ? t : null,
            Columns = d.Columns,
            Query = d.Query is { Length: > 0 } q ? q : null,
            TimeColumn = d.TimeColumn,
            TimeUnit = (FbmqTimeUnit)(int)d.TimeUnit,
            TimeOffsetMinutes = d.TimeOffsetMinutes,
            CursorColumn = d.CursorColumn,
        };
    }
}
