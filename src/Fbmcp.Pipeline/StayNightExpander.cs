// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline;

/// <summary>
/// Expands a multi-night reservation record <c>[startAttr, endAttr)</c> into one record per stay night,
/// prorating numeric attributes listed in <see cref="ExpandConfig.SplitAttrs"/> evenly across nights.
/// </summary>
public static class StayNightExpander
{
    public static IReadOnlyList<Dictionary<string, string?>> Expand(
        IReadOnlyDictionary<string, string?> row,
        ExpandConfig config,
        bool decimalComma = false)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(config);

        if (!row.TryGetValue(config.StartAttr, out string? startRaw)
            || !row.TryGetValue(config.EndAttr, out string? endRaw)
            || !TryParseDay(startRaw, out DateOnly start)
            || !TryParseDay(endRaw, out DateOnly end))
        {
            return [new Dictionary<string, string?>(row, StringComparer.Ordinal)];
        }

        int nights = end.DayNumber - start.DayNumber;
        if (nights <= 0)
        {
            return [new Dictionary<string, string?>(row, StringComparer.Ordinal)];
        }

        int cap = config.MaxNights is >= 1 and <= 366 ? config.MaxNights : 365;
        int count = Math.Min(nights, cap);
        var splitSet = new HashSet<string>(config.SplitAttrs, StringComparer.Ordinal);
        var prorated = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (string attr in splitSet)
        {
            if (row.TryGetValue(attr, out string? raw) && !string.IsNullOrWhiteSpace(raw))
            {
                string norm = decimalComma ? raw.Trim().Replace(".", "").Replace(',', '.') : raw.Trim();
                if (double.TryParse(norm, NumberStyles.Float, CultureInfo.InvariantCulture, out double total) && double.IsFinite(total))
                {
                    string perNight = (total / count).ToString("G15", CultureInfo.InvariantCulture);
                    prorated[attr] = decimalComma ? perNight.Replace('.', ',') : perNight;
                }
            }
        }

        var result = new List<Dictionary<string, string?>>(count);
        for (int i = 0; i < count; i++)
        {
            var copy = new Dictionary<string, string?>(row, StringComparer.Ordinal);
            copy[config.NightAttr] = start.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            copy["night_index"] = (i + 1).ToString(CultureInfo.InvariantCulture);
            foreach ((string k, string v) in prorated)
            {
                copy[k] = v;
            }
            result.Add(copy);
        }
        return result;
    }

    private static bool TryParseDay(string? raw, out DateOnly day)
    {
        day = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.Length >= 10 && DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
            return true;
        if (DateOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
            return true;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
        {
            day = DateOnly.FromDateTime(dto.UtcDateTime);
            return true;
        }
        return false;
    }
}
