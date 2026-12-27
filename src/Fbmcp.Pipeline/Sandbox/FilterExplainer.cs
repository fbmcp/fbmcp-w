// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using Fbmcp.Config.Model;
using Fbmcp.Config.Native;
using Fbmp;

namespace Fbmcp.Pipeline.Sandbox;

/// <summary>
/// Splits <c>parse.filter</c> into its conditions (the leaves of the config tree, in config order), so an fbmp
/// explain session can test each one as a probe, and then says which condition rejected a record.
/// The tree is the user's config, not fbmp's compiled form, so the answer points at
/// the field the user wrote. Sandbox only.
/// </summary>
internal sealed class FilterExplainer : IDisposable
{
    private readonly Node? _root;
    private readonly List<FbmpFilter> _probes = [];
    private readonly List<ExplainCondition> _conditions = [];

    private FilterExplainer(FilterNode? root)
    {
        try
        {
            _root = root is null ? null : Build(root, "/parse/filter");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The probes, one per condition, for <see cref="FbmpSession.CreateExplain"/>.</summary>
    public IReadOnlyList<FbmpFilter> Probes => _probes;

    /// <summary>Every condition and group of the filter, in config order. Leaves have a probe index.</summary>
    public IReadOnlyList<ExplainCondition> Conditions => _conditions;

    /// <summary>Splits <paramref name="filter"/>; null (no filter) keeps every record.</summary>
    public static FilterExplainer Build(FilterNode? filter) => new(filter);

    /// <summary>
    /// The condition that rejected a record whose probe <c>k</c> passed when <paramref name="passed"/>(k) is true,
    /// or null when the filter passes. AND: its first failing part, in config order. OR: the group itself, when no
    /// alternative passed. NOT: the NOT itself, when what it negates passed.
    /// </summary>
    public ExplainCondition? FirstFailure(Func<int, bool> passed)
    {
        if (_root is null)
        {
            return null;
        }
        (bool ok, Node? culprit) = Eval(_root, passed);
        return ok ? null : culprit!.Condition;
    }

    public void Dispose()
    {
        foreach (FbmpFilter p in _probes)
        {
            p.Dispose();
        }
        _probes.Clear();
    }

    private static (bool Ok, Node? Culprit) Eval(Node n, Func<int, bool> passed)
    {
        switch (n.Kind)
        {
            case NodeKind.Leaf:
                return passed(n.Probe) ? (true, null) : (false, n);
            case NodeKind.And:
                foreach (Node c in n.Children)
                {
                    (bool ok, Node? culprit) = Eval(c, passed);
                    if (!ok)
                    {
                        return (false, culprit);
                    }
                }
                return (true, null);
            case NodeKind.Or:
                foreach (Node c in n.Children)
                {
                    if (Eval(c, passed).Ok)
                    {
                        return (true, null);
                    }
                }
                return (false, n);
            default:
                return Eval(n.Children[0], passed).Ok ? (false, n) : (true, null);
        }
    }

    private Node Build(FilterNode f, string path)
    {
        IReadOnlyList<string> ops = f.Operators();
        if (ops.Count != 1)
        {
            throw new ArgumentException($"{path}: a filter node needs exactly one operator, not {ops.Count}.");
        }
        switch (ops[0])
        {
            case "and":
            case "or":
                {
                    IReadOnlyList<FilterNode> items = ops[0] == "and" ? f.And! : f.Or!;
                    var group = new Node(ops[0] == "and" ? NodeKind.And : NodeKind.Or, Add(path, ops[0] == "and"
                        ? $"all of {items.Count} conditions"
                        : $"none of {items.Count} alternatives matched", -1));
                    for (int i = 0; i < items.Count; i++)
                    {
                        group.Children.Add(Build(items[i], $"{path}/{ops[0]}/{i}"));
                    }
                    return group;
                }
            case "not":
                {
                    var not = new Node(NodeKind.Not, Add(path, $"not ({Describe(f.Not!)})", -1));
                    not.Children.Add(Build(f.Not!, path + "/not"));
                    return not;
                }
            default:
                {
                    FbmpFilter probe = NativeMapping.CompileFilter(f)!;
                    _probes.Add(probe);
                    int index = _probes.Count - 1;
                    return new Node(NodeKind.Leaf, Add(path, Describe(f), index)) { Probe = index };
                }
        }
    }

    private ExplainCondition Add(string path, string text, int probe)
    {
        var c = new ExplainCondition(_conditions.Count, path, text, probe);
        _conditions.Add(c);
        return c;
    }

    /// <summary>A short human text for a filter node, e.g. <c>level equals "ERROR"</c>.</summary>
    internal static string Describe(FilterNode f)
    {
        IReadOnlyList<string> ops = f.Operators();
        string op = ops.Count == 1 ? ops[0] : "?";
        string where = f.Attribute ?? "the line";
        string ci = f.CaseInsensitive ? " (any case)" : "";
        return op switch
        {
            "all" => "every line",
            "none" => "no line",
            "timeRange" => $"time in [{Time(f.TimeRange!.From)}, {Time(f.TimeRange.To)})",
            "contains" => $"{where} contains \"{f.Contains}\"{ci}",
            "equals" => $"{where} equals \"{f.EqualTo}\"{ci}",
            "prefix" => $"{where} starts with \"{f.Prefix}\"{ci}",
            "exists" => $"{where} exists",
            "regex" => $"{where} matches /{f.Regex}/{ci}",
            "and" => $"all of {f.And!.Count} conditions",
            "or" => $"any of {f.Or!.Count} alternatives",
            "not" => $"not ({Describe(f.Not!)})",
            _ => "an invalid filter node",
        };
    }

    private static string Time(long ns) => ns switch
    {
        long.MinValue => "-∞",
        long.MaxValue => "∞",
        _ => DateTimeOffset.FromUnixTimeMilliseconds(ns / 1_000_000).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
    };

    private enum NodeKind { Leaf, And, Or, Not }

    private sealed class Node(NodeKind kind, ExplainCondition condition)
    {
        public NodeKind Kind { get; } = kind;
        public ExplainCondition Condition { get; } = condition;
        public List<Node> Children { get; } = [];
        public int Probe { get; init; } = -1;
    }
}

/// <summary>
/// One condition or group of <c>parse.filter</c>. <see cref="Path"/> is a JSON pointer into the workflow
/// (<c>/parse/filter/and/1</c>), so an editor can point at the field. <see cref="Probe"/> is -1 for groups.
/// </summary>
public sealed record ExplainCondition(int Index, string Path, string Text, int Probe);
