// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.RegularExpressions;
using Fbmcp.Config.Model;

namespace Fbmcp.Pipeline;

/// <summary>
/// Reads the day of a written date by the same rules as fbmp reads the row's time (fbmp docs/features/parsers.md,
/// Timestamps): <c>parse.settings.date_order</c> says whether the day or the month comes first, and without it a date
/// that could be either, such as <c>02/11/2026</c>, is refused instead of guessed. The day is the one written; a time
/// or zone after it does not move it.
/// </summary>
internal sealed partial class DayReader
{
    private enum Order { Auto, DayFirst, MonthFirst, YearFirst }

    private static readonly string[] Months =
        ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];

    private readonly Order _order;

    public DayReader(ParseConfig? parse = null)
    {
        _order = parse?.Settings.GetValueOrDefault("date_order") switch
        {
            "dmy" => Order.DayFirst,
            "mdy" => Order.MonthFirst,
            "ymd" => Order.YearFirst,
            _ => OrderOf(parse?.Settings.GetValueOrDefault("time_format")),
        };
    }

    public bool TryRead(string? text, out DateOnly day)
    {
        day = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = Weekday().Replace(text.Trim(), "", 1);

        // Year first is never ambiguous: 2026-11-02, 2026/11/2, 2026-Nov-02.
        if (YearFirst().Match(s) is { Success: true } iso)
            return TryDay(Number(iso, "y"), Month(iso.Groups["m"].Value), Number(iso, "d"), out day);
        if (Numeric().Match(s) is { Success: true } n)
            return TryNumeric(Number(n, "a"), Number(n, "b"), n.Groups["a"].Length, n.Groups["c"].Value, out day);
        // 2 November 2026, 02-Nov-26, Nov 2, 2026.
        Match named = DayThenName().Match(s);
        if (!named.Success) named = NameThenDay().Match(s);
        return named.Success
            && TryDay(Year(named.Groups["y"].Value), Month(named.Groups["m"].Value), Number(named, "d"), out day);
    }

    private bool TryNumeric(int a, int b, int aDigits, string c, out DateOnly day)
    {
        day = default;
        if (_order == Order.YearFirst)
            return aDigits == 2 && c.Length <= 2 && TryDay(TwoDigitYear(a), b, int.Parse(c, CultureInfo.InvariantCulture), out day);
        if (c.Length is not (2 or 4)) return false;
        int year = Year(c);
        return _order switch
        {
            Order.DayFirst => TryDay(year, b, a, out day),
            Order.MonthFirst => TryDay(year, a, b, out day),
            _ when a > 12 || a == b => TryDay(year, b, a, out day),
            _ when b > 12 => TryDay(year, a, b, out day),
            _ => false, // 02/11/2026: day or month first? Not guessed.
        };
    }

    /// <summary>The order a layout such as <c>%d/%m/%Y</c> writes dates in; a named format has none.</summary>
    private static Order OrderOf(string? layout)
    {
        if (layout is null) return Order.Auto;
        if (layout.Contains("%D", StringComparison.Ordinal)) return Order.MonthFirst;
        int month = layout.IndexOf("%m", StringComparison.Ordinal);
        int day = Math.Max(layout.IndexOf("%d", StringComparison.Ordinal), layout.IndexOf("%e", StringComparison.Ordinal));
        int year = Math.Max(layout.IndexOf("%y", StringComparison.Ordinal), layout.IndexOf("%Y", StringComparison.Ordinal));
        if (month < 0 || day < 0) return Order.Auto;
        if (year >= 0 && year < month && year < day) return Order.YearFirst;
        return day < month ? Order.DayFirst : Order.MonthFirst;
    }

    private static bool TryDay(int year, int month, int day, out DateOnly result)
    {
        result = default;
        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
        result = new DateOnly(year, month, day);
        return true;
    }

    private static int Number(Match m, string group) => int.Parse(m.Groups[group].ValueSpan, CultureInfo.InvariantCulture);

    private static int Year(string digits)
    {
        int year = int.Parse(digits, CultureInfo.InvariantCulture);
        return digits.Length == 2 ? TwoDigitYear(year) : year;
    }

    // As fbmp: 00-69 is 2000-2069, 70-99 is 1970-1999.
    private static int TwoDigitYear(int year) => year < 70 ? 2000 + year : 1900 + year;

    /// <summary>A month's number: digits, or its English name in full, in three letters, or "Sept". 0 for anything else.</summary>
    private static int Month(string text)
    {
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int number)) return number;
        string name = text.ToLowerInvariant();
        return name == "sept" ? 9
            : Array.FindIndex(Months, m => m == name || (name.Length == 3 && m.StartsWith(name, StringComparison.Ordinal))) + 1;
    }

    // A date ends at the end of the text, at a time ("T10:30", " 10:30"), or at anything that is not part of a number or word.
    private const string End = @"(?=$|[Tt][0-9]|[^0-9A-Za-z:])";
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    [GeneratedRegex(@"^(?:mon(?:day)?|tue(?:s|sday)?|wed(?:nesday)?|thu(?:rs|rsday)?|fri(?:day)?|sat(?:urday)?|sun(?:day)?)\b[., ]*", Options)]
    private static partial Regex Weekday();

    [GeneratedRegex(@"^(?<y>[0-9]{4})(?<s>[-/.])(?<m>[0-9]{1,2}|[a-z]{3,9})\k<s>(?<d>[0-9]{1,2})" + End, Options)]
    private static partial Regex YearFirst();

    [GeneratedRegex(@"^(?<a>[0-9]{1,2})(?<s>[-/.])(?<b>[0-9]{1,2})\k<s>(?<c>[0-9]{1,4})" + End, Options)]
    private static partial Regex Numeric();

    [GeneratedRegex(@"^(?<d>[0-9]{1,2})(?:(?<s>[-/.])(?<m>[a-z]{3,9})\k<s>(?<y>[0-9]{4}|[0-9]{2})|(?:st|nd|rd|th)? *(?<m>[a-z]{3,9})[., ]+(?<y>[0-9]{4}))" + End, Options)]
    private static partial Regex DayThenName();

    [GeneratedRegex(@"^(?<m>[a-z]{3,9})[-/. ]+(?<d>[0-9]{1,2})(?:st|nd|rd|th)?[, ]+(?<y>[0-9]{4})" + End, Options)]
    private static partial Regex NameThenDay();
}
