// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace Fbmcp.Pipeline.Measures;

/// <summary>
/// The spread of a measure's values (docs/features/measures.md). It keeps every distinct value with its count while there
/// are at most <see cref="MaxExact"/> of them, so grades or scores stay exact. Past that it keeps signed log buckets:
/// a positive value <c>x</c> goes to bucket <c>floor(ln(x) / ln(1.02))</c>, a negative one to the same bucket of
/// <c>-x</c> on the negative side, and zero to its own count. A bucket's value is within 1% of every value in it.
/// Sketches merge by adding counts; fbmcp-c keeps a copy of this class that must give the same JSON.
/// <para>JSON: exact <c>{"v":[value,…],"n":[count,…]}</c>, values ascending; bucketed
/// <c>{"b":[…],"n":[…],"nb":[…],"nn":[…],"z":count}</c>, positive buckets then negative ones, indexes ascending.</para>
/// </summary>
public sealed class ValueSketch
{
    /// <summary>The most distinct values kept exactly.</summary>
    public const int MaxExact = 64;

    /// <summary>The ratio between bucket edges.</summary>
    public const double Gamma = 1.02;

    private static readonly double LogGamma = Math.Log(Gamma);

    private SortedDictionary<double, long>? _exact = [];
    private readonly SortedDictionary<int, long> _positive = [];
    private readonly SortedDictionary<int, long> _negative = [];
    private long _zero;

    /// <summary>How many values were added.</summary>
    public long Count { get; private set; }

    /// <summary>How many values or buckets it holds: what its memory grows with.</summary>
    public int Entries => _exact?.Count ?? _positive.Count + _negative.Count;

    /// <summary>True while every distinct value is kept.</summary>
    public bool IsExact => _exact is not null;

    /// <summary>The bucket of a value's magnitude (not zero).</summary>
    public static int Bucket(double magnitude) => (int)Math.Floor(Math.Log(magnitude) / LogGamma);

    /// <summary>The magnitude a bucket stands for: the point equally far, relatively, from both edges.</summary>
    public static double BucketValue(int bucket) => 2 * Math.Pow(Gamma, bucket + 1) / (Gamma + 1);

    public void Add(double value) => Add(value, 1);

    public void Add(double value, long count)
    {
        if (count <= 0 || !double.IsFinite(value)) return;
        if (value == 0) value = 0; // -0 and 0 are one value.
        Count += count;
        if (_exact is not null)
        {
            _exact[value] = _exact.GetValueOrDefault(value) + count;
            if (_exact.Count > MaxExact) ToBuckets();
            return;
        }
        AddBucketed(value, count);
    }

    public void Merge(ValueSketch other)
    {
        if (other._exact is not null)
        {
            foreach ((double v, long n) in other._exact) Add(v, n);
            return;
        }
        if (_exact is not null) ToBuckets();
        foreach ((int b, long n) in other._positive) _positive[b] = _positive.GetValueOrDefault(b) + n;
        foreach ((int b, long n) in other._negative) _negative[b] = _negative.GetValueOrDefault(b) + n;
        _zero += other._zero;
        Count += other.Count;
    }

    private void AddBucketed(double value, long count)
    {
        if (value == 0) _zero += count;
        else if (value > 0) _positive[Bucket(value)] = _positive.GetValueOrDefault(Bucket(value)) + count;
        else _negative[Bucket(-value)] = _negative.GetValueOrDefault(Bucket(-value)) + count;
    }

    private void ToBuckets()
    {
        SortedDictionary<double, long> exact = _exact!;
        _exact = null;
        foreach ((double v, long n) in exact) AddBucketed(v, n);
    }

    /// <summary>The values in ascending order with their counts: exact values, or each bucket's value.</summary>
    public IEnumerable<(double Value, long Count)> Points()
    {
        if (_exact is not null)
        {
            foreach ((double v, long n) in _exact) yield return (v, n);
            yield break;
        }
        foreach ((int b, long n) in _negative.Reverse()) yield return (-BucketValue(b), n);
        if (_zero > 0) yield return (0, _zero);
        foreach ((int b, long n) in _positive) yield return (BucketValue(b), n);
    }

    /// <summary>The value of rank <c>ceil(q × count)</c> (at least 1); null when empty.</summary>
    public double? Quantile(double q)
    {
        if (Count == 0) return null;
        long rank = Math.Max(1, (long)Math.Ceiling(q * Count));
        long seen = 0;
        double last = 0;
        foreach ((double v, long n) in Points())
        {
            seen += n;
            last = v;
            if (seen >= rank) return v;
        }
        return last;
    }

    public void Write(Utf8JsonWriter j)
    {
        j.WriteStartObject();
        if (_exact is not null)
        {
            j.WriteStartArray("v"u8);
            foreach (double v in _exact.Keys) j.WriteNumberValue(v);
            j.WriteEndArray();
            j.WriteStartArray("n"u8);
            foreach (long n in _exact.Values) j.WriteNumberValue(n);
            j.WriteEndArray();
        }
        else
        {
            WriteBuckets(j, "b"u8, "n"u8, _positive);
            WriteBuckets(j, "nb"u8, "nn"u8, _negative);
            j.WriteNumber("z"u8, _zero);
        }
        j.WriteEndObject();
    }

    private static void WriteBuckets(Utf8JsonWriter j, ReadOnlySpan<byte> indexes, ReadOnlySpan<byte> counts, SortedDictionary<int, long> buckets)
    {
        j.WriteStartArray(indexes);
        foreach (int b in buckets.Keys) j.WriteNumberValue(b);
        j.WriteEndArray();
        j.WriteStartArray(counts);
        foreach (long n in buckets.Values) j.WriteNumberValue(n);
        j.WriteEndArray();
    }

    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var j = new Utf8JsonWriter(buffer)) Write(j);
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}
