// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Fbmcp.Config.Model;

/// <summary>
/// Safe arithmetic expression parser/evaluator for <c>derive[].expr</c> (schemaVersion 5).
/// Supports numeric literals, attribute identifiers (<c>[A-Za-z_][A-Za-z0-9_.-]*</c>),
/// unary <c>+</c>/<c>-</c>, binary <c>+</c>, <c>-</c>, <c>*</c>, <c>/</c>, and parentheses.
/// </summary>
public sealed class DeriveExpression
{
    private readonly Node _root;

    private DeriveExpression(Node root, IReadOnlyList<string> referencedAttrs)
    {
        _root = root;
        ReferencedAttrs = referencedAttrs;
    }

    public IReadOnlyList<string> ReferencedAttrs { get; }

    public static bool TryParse(string? expr, out DeriveExpression? parsed, out string? error)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(expr))
        {
            error = "expression must not be empty";
            return false;
        }
        var parser = new Parser(expr);
        if (!parser.TryParseExpression(out Node? root, out error))
        {
            return false;
        }
        if (!parser.AtEnd)
        {
            error = $"unexpected token at position {parser.Position}";
            return false;
        }
        parsed = new DeriveExpression(root!, parser.Attrs);
        error = null;
        return true;
    }

    public bool TryEvaluate(ReadOnlySpan<double> values, ReadOnlySpan<bool> present, out double result)
    {
        if (!_root.TryEval(values, present, out result)) return false;
        return double.IsFinite(result);
    }

    private abstract class Node
    {
        public abstract bool TryEval(ReadOnlySpan<double> values, ReadOnlySpan<bool> present, out double result);
    }

    private sealed class ConstNode(double value) : Node
    {
        public override bool TryEval(ReadOnlySpan<double> values, ReadOnlySpan<bool> present, out double result)
        {
            result = value;
            return true;
        }
    }

    private sealed class AttrNode(int index) : Node
    {
        public override bool TryEval(ReadOnlySpan<double> values, ReadOnlySpan<bool> present, out double result)
        {
            if ((uint)index < (uint)present.Length && present[index])
            {
                result = values[index];
                return true;
            }
            result = 0;
            return false;
        }
    }

    private sealed class NegNode(Node inner) : Node
    {
        public override bool TryEval(ReadOnlySpan<double> values, ReadOnlySpan<bool> present, out double result)
        {
            if (!inner.TryEval(values, present, out double v))
            {
                result = 0;
                return false;
            }
            result = -v;
            return true;
        }
    }

    private sealed class BinNode(char op, Node left, Node right) : Node
    {
        public override bool TryEval(ReadOnlySpan<double> values, ReadOnlySpan<bool> present, out double result)
        {
            if (!left.TryEval(values, present, out double l) || !right.TryEval(values, present, out double r))
            {
                result = 0;
                return false;
            }
            switch (op)
            {
                case '+': result = l + r; return true;
                case '-': result = l - r; return true;
                case '*': result = l * r; return true;
                case '/':
                    if (r == 0) { result = 0; return false; }
                    result = l / r;
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }
    }

    private ref struct Parser(string text)
    {
        private readonly string _text = text;
        private int _pos = 0;
        private readonly List<string> _attrs = [];
        private readonly Dictionary<string, int> _attrIndex = new(StringComparer.Ordinal);

        public readonly int Position => _pos;
        public readonly IReadOnlyList<string> Attrs => _attrs;

        public bool AtEnd
        {
            get
            {
                SkipWs();
                return _pos >= _text.Length;
            }
        }

        public bool TryParseExpression(out Node? node, out string? error) => TryParseAddSub(out node, out error);

        private bool TryParseAddSub(out Node? node, out string? error)
        {
            if (!TryParseMulDiv(out node, out error)) return false;
            while (true)
            {
                SkipWs();
                if (_pos >= _text.Length) break;
                char op = _text[_pos];
                if (op is not ('+' or '-')) break;
                _pos++;
                if (!TryParseMulDiv(out Node? right, out error)) return false;
                node = new BinNode(op, node!, right!);
            }
            return true;
        }

        private bool TryParseMulDiv(out Node? node, out string? error)
        {
            if (!TryParseUnary(out node, out error)) return false;
            while (true)
            {
                SkipWs();
                if (_pos >= _text.Length) break;
                char op = _text[_pos];
                if (op is not ('*' or '/')) break;
                _pos++;
                if (!TryParseUnary(out Node? right, out error)) return false;
                node = new BinNode(op, node!, right!);
            }
            return true;
        }

        private bool TryParseUnary(out Node? node, out string? error)
        {
            SkipWs();
            if (_pos < _text.Length && _text[_pos] is ('+' or '-'))
            {
                char op = _text[_pos++];
                if (!TryParseUnary(out Node? inner, out error)) { node = null; return false; }
                node = op == '-' ? new NegNode(inner!) : inner;
                return true;
            }
            return TryParsePrimary(out node, out error);
        }

        private bool TryParsePrimary(out Node? node, out string? error)
        {
            node = null;
            SkipWs();
            if (_pos >= _text.Length)
            {
                error = "unexpected end of expression";
                return false;
            }
            char c = _text[_pos];
            if (c == '(')
            {
                _pos++;
                if (!TryParseExpression(out node, out error)) return false;
                SkipWs();
                if (_pos >= _text.Length || _text[_pos] != ')')
                {
                    error = $"expected ')' at position {_pos}";
                    return false;
                }
                _pos++;
                return true;
            }
            if (char.IsAsciiDigit(c) || c == '.')
            {
                int start = _pos;
                bool seenDot = false;
                while (_pos < _text.Length)
                {
                    char ch = _text[_pos];
                    if (char.IsAsciiDigit(ch)) _pos++;
                    else if (ch == '.' && !seenDot) { seenDot = true; _pos++; }
                    else break;
                }
                if (_pos < _text.Length && _text[_pos] is ('e' or 'E'))
                {
                    _pos++;
                    if (_pos < _text.Length && _text[_pos] is ('+' or '-')) _pos++;
                    int expStart = _pos;
                    while (_pos < _text.Length && char.IsAsciiDigit(_text[_pos])) _pos++;
                    if (_pos == expStart)
                    {
                        error = $"invalid exponent at position {start}";
                        return false;
                    }
                }
                string numText = _text[start.._pos];
                if (!double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) || !double.IsFinite(val))
                {
                    error = $"invalid number '{numText}' at position {start}";
                    return false;
                }
                node = new ConstNode(val);
                error = null;
                return true;
            }
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = _pos++;
                while (_pos < _text.Length && IsIdentChar(_text[_pos])) _pos++;
                // Do not let trailing '.' count unless followed by identifier char.
                while (_pos > start + 1 && _text[_pos - 1] == '.') _pos--;
                string name = _text[start.._pos];
                if (!_attrIndex.TryGetValue(name, out int idx))
                {
                    idx = _attrs.Count;
                    _attrs.Add(name);
                    _attrIndex[name] = idx;
                }
                node = new AttrNode(idx);
                error = null;
                return true;
            }
            error = $"unexpected character '{c}' at position {_pos}";
            return false;
        }

        private void SkipWs()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
        }

        private static bool IsIdentChar(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.';
    }
}
