// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Pipeline.Rules;

/// <summary>
/// A histogram of durations from which percentiles can be read within 1%, and which can be merged by adding counts
/// (docs/features/rules.md). Bucket <c>i</c> holds whole milliseconds <c>ms</c> with
/// <c>floor(ln(ms) / ln(1.02)) == i</c>; durations under 1 ms go to bucket -1. Its JSON is sparse:
/// <c>{"b":[index,…],"n":[count,…]}</c> with indexes ascending.
/// </summary>
public sealed class DurationSketch
{
    /// <summary>The ratio between bucket edges.</summary>
    public const double Gamma = 1.02;

    /// <summary>The bucket of durations under 1 ms.</summary>
    public const int ZeroBucket = -1;

    private static readonly double LogGamma = Math.Log(Gamma);
    private readonly SortedDictionary<int, long> _buckets = [];

    /// <summary>How many durations were added.</summary>
    public long Count { get; private set; }

    /// <summary>The non-empty buckets, ascending.</summary>
    public IEnumerable<KeyValuePair<int, long>> Buckets => _buckets;

    /// <summary>The bucket of a duration in whole milliseconds.</summary>
    public static int Bucket(long ms) => ms < 1 ? ZeroBucket : (int)Math.Floor(Math.Log(ms) / LogGamma);

    /// <summary>
    /// The value a bucket stands for: 0 for the zero bucket, else the point whose relative distance to both edges is
    /// the same, <c>2γ^(i+1) / (γ + 1)</c>, so any value in the bucket is within <c>(γ-1)/(γ+1)</c> (under 1%) of it.
    /// </summary>
    public static double Value(int bucket) =>
        bucket == ZeroBucket ? 0 : 2 * Math.Pow(Gamma, bucket + 1) / (Gamma + 1);

    public void Add(long ms) => Add(Bucket(ms), 1);

    public void Add(int bucket, long count)
    {
        if (count <= 0) return;
        _buckets[bucket] = _buckets.GetValueOrDefault(bucket) + count;
        Count += count;
    }

    public void Merge(DurationSketch other)
    {
        foreach (var (bucket, count) in other._buckets)
        {
            Add(bucket, count);
        }
    }

    /// <summary>
    /// The <paramref name="q"/> quantile (0-1): the value of the bucket that holds the value of rank
    /// <c>ceil(q × count)</c> (at least 1). Null when the sketch is empty.
    /// </summary>
    public double? Quantile(double q)
    {
        if (Count == 0) return null;
        long rank = Math.Max(1, (long)Math.Ceiling(q * Count));
        long seen = 0;
        foreach (var (bucket, count) in _buckets)
        {
            seen += count;
            if (seen >= rank) return Value(bucket);
        }
        return Value(_buckets.Keys.Last());
    }

    /// <summary>The bucket indexes and counts, ascending, as the JSON's <c>b</c> and <c>n</c>.</summary>
    public (int[] B, long[] N) ToArrays() => ([.. _buckets.Keys], [.. _buckets.Values]);

    public static DurationSketch FromArrays(IReadOnlyList<int> b, IReadOnlyList<long> n)
    {
        if (b.Count != n.Count) throw new ArgumentException("b and n differ in length.", nameof(n));
        var sketch = new DurationSketch();
        for (int i = 0; i < b.Count; i++)
        {
            sketch.Add(b[i], n[i]);
        }
        return sketch;
    }
}
