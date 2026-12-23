// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Fbmcp.Pipeline;

/// <summary>
/// One deduplicated attribute of a record, as the bridge sorts and writes it. A value read from a record batch stays
/// as the batch's UTF-8 bytes (<see cref="FromBatch"/>) and becomes a string only when <see cref="FirstValue"/> or
/// <see cref="Value"/> is read, so most values are written to the NDJSON line without one. Such an attribute is valid
/// only while its batch is: the bridge uses it while it writes the record and drops it after.
/// </summary>
internal unsafe struct RowAttr
{
    public string Key;

    /// <summary>Every value, for <c>duplicateAttributes: array</c> when the key repeats.</summary>
    public List<string>? Values;

    private string? _value;
    private string? _first;
    private byte* _utf8;
    private int _utf8Length;

    /// <summary>The value written when the record has one (the last one for <c>duplicateAttributes: last</c>).</summary>
    public string Value
    {
        readonly get => _value ?? FirstValue;
        set => _value = value;
    }

    /// <summary>The first value the record had for the key: what summaries and categories group by.</summary>
    public string FirstValue
    {
        readonly get => _first ?? Encoding.UTF8.GetString(_utf8, _utf8Length);
        set => _first = value;
    }

    /// <summary>The value's UTF-8 bytes while it is still the batch's own; false once it is a string.</summary>
    public readonly bool TryGetUtf8(out ReadOnlySpan<byte> utf8)
    {
        utf8 = new ReadOnlySpan<byte>(_utf8, _utf8Length);
        return _value is null && _first is null;
    }

    /// <summary>An attribute whose value is <paramref name="utf8"/>, from a record batch (native memory, never moved).</summary>
    public static RowAttr FromBatch(string key, ReadOnlySpan<byte> utf8) => new()
    {
        Key = key,
        _utf8 = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(utf8)),
        _utf8Length = utf8.Length,
    };
}
