// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Fbmcp.Pipeline.Segments;

namespace Fbmcp.Pipeline;

/// <summary>
/// Notices values that are numbers only with the other decimal mark than the workflow's, so a wrong
/// <c>parse.decimal</c> is said rather than silently leaving amounts as text. Looks at the first
/// <see cref="Sample"/> records of a run; it never changes how a value is read.
/// </summary>
internal sealed class DecimalHints(IReadOnlyList<string> attributes, bool decimalComma)
{
    public const int Sample = 5000;

    private readonly byte[][] _keys = [.. attributes.Select(Encoding.UTF8.GetBytes)];
    private readonly int[] _count = new int[attributes.Count];
    private readonly string?[] _example = new string?[attributes.Count];
    private readonly int[] _negative = new int[attributes.Count];
    private readonly string?[] _negativeExample = new string?[attributes.Count];
    private int _seen;

    public void Add(in RecordBatchView batch)
    {
        for (int i = 0; i < batch.Count && _seen < Sample; i++, _seen++)
        {
            int begin = batch.AttrBegin(i), n = batch.AttrCount(i);
            for (int k = 0; k < n; k++)
            {
                ReadOnlySpan<byte> key = batch.AttrKey(begin + k);
                for (int a = 0; a < _keys.Length; a++)
                {
                    if (key.SequenceEqual(_keys[a])) Look(a, batch.AttrValue(begin + k));
                }
            }
        }
    }

    internal void Look(int a, ReadOnlySpan<byte> value)
    {
        if (IsAccountingNegative(value))
        {
            _negative[a]++;
            _negativeExample[a] ??= Encoding.UTF8.GetString(value);
            return;
        }
        if (value.IsEmpty || !NumberReader.MayStart(value[0])) return;
        if (NumberReader.TryRead(value, decimalComma, out _) || !NumberReader.TryRead(value, !decimalComma, out _)) return;
        _count[a]++;
        _example[a] ??= Encoding.UTF8.GetString(value);
    }

    /// <summary>"100-" and "(100)": negatives as some systems write them, which stay text.</summary>
    private bool IsAccountingNegative(ReadOnlySpan<byte> value)
    {
        ReadOnlySpan<byte> v = value.Trim(" \t"u8);
        ReadOnlySpan<byte> inner = v.Length < 2 ? default
            : v[^1] == '-' ? v[..^1]
            : v[0] == '(' && v[^1] == ')' ? v[1..^1]
            : default;
        return !inner.IsEmpty && inner[0] != '-' && NumberReader.TryRead(inner, decimalComma, out _);
    }

    public IEnumerable<string> Warnings()
    {
        (string kind, string mark) = decimalComma ? ("point", ".") : ("comma", ",");
        for (int a = 0; a < attributes.Count; a++)
        {
            if (_negative[a] > 0)
                yield return $"{attributes[a]}: {_negative[a]} values such as '{_negativeExample[a]}' were kept as text; a negative number is written -100";
            if (_count[a] > 0)
                yield return $"{attributes[a]}: {_count[a]} values such as '{_example[a]}' are numbers only with a decimal {kind} and were kept as text; set parse.decimal to \"{mark}\"";
        }
    }
}
