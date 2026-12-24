// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Config.Model;
using Xunit;

namespace Fbmcp.Pipeline.Tests;

/// <summary>Dates that <c>derive.dateDiffDays</c> reads: the same day as fbmp reads, or none.</summary>
public sealed class DateDiffTests : IDisposable
{
    private readonly Fixture _fx = new();

    public void Dispose() => _fx.Dispose();

    [Theory]
    // Never ambiguous, whatever the order is set to.
    [InlineData(null, "2026-11-02", "2026-11-02")]
    [InlineData("dmy", "2026-11-02T23:30:00-05:00", "2026-11-02")]
    [InlineData("mdy", "2026/11/2 10:00", "2026-11-02")]
    [InlineData(null, "13/11/2026", "2026-11-13")]
    [InlineData(null, "11/13/2026", "2026-11-13")]
    [InlineData(null, "11.11.2026", "2026-11-11")]
    [InlineData(null, "02-Nov-26", "2026-11-02")]
    [InlineData(null, "Mon, 2 November 2026", "2026-11-02")]
    [InlineData(null, "Nov 2, 2026 4:05 PM", "2026-11-02")]
    // The order decides.
    [InlineData("dmy", "02/11/2026", "2026-11-02")]
    [InlineData("dmy", " 2.11.26 ", "2026-11-02")]
    [InlineData("dmy", "02/11/2026 10:00 PM", "2026-11-02")]
    [InlineData("mdy", "02/11/2026", "2026-02-11")]
    [InlineData("ymd", "26-11-02", "2026-11-02")]
    [InlineData("dmy", "01/02/70", "1970-02-01")]
    // Refused, not guessed.
    [InlineData(null, "02/11/2026", null)]
    [InlineData("auto", "02/11/2026 10:00 PM", null)]
    [InlineData("dmy", "11/13/2026", null)]
    [InlineData("dmy", "31/02/2026", null)]
    [InlineData("dmy", "10:30", null)]
    [InlineData("dmy", "3 July 10:30", null)]
    [InlineData("dmy", "02/11-2026", null)]
    [InlineData("dmy", "2026-11-021", null)]
    [InlineData("dmy", "20261102", null)]
    [InlineData("dmy", "", null)]
    public void A_date_is_read_as_the_config_says_or_not_at_all(string? order, string text, string? day)
    {
        var parse = new ParseConfig();
        if (order is not null) parse.Settings["date_order"] = order;
        AssertDay(parse, text, day);
    }

    [Theory]
    [InlineData("%d/%m/%Y %H:%M", "2026-11-02")]
    [InlineData("%D", "2026-02-11")]
    [InlineData("%m/%d/%Y", "2026-02-11")]
    [InlineData("iso8601", null)]
    public void Without_date_order_the_layout_of_the_time_gives_it(string format, string? day)
    {
        var parse = new ParseConfig();
        parse.Settings["time_format"] = format;
        AssertDay(parse, "02/11/2026", day);
    }

    [Fact]
    public void Day_first_bookings_get_their_time_nights_and_lead_time()
    {
        RunResult r = Bookings("""
            "columns": "ts=Arrival,arrival_date=Arrival,booking_date=Booked,departure_date=Departure", "date_order": "dmy"
            """);

        Assert.True(r.Status == RunStatus.Succeeded, r.Error);
        Assert.Empty(r.Warnings);
        Assert.Equal(["2026-11-01", "2026-11-13", "2026-11-28"], r.Summary.Select(s => s.Group["day"]).Order(StringComparer.Ordinal));
        Assert.Equal(["B1,1,5", "B2,2,18", "B3,5,30"], Rows());
    }

    [Fact]
    public void Dates_that_could_be_either_way_give_no_number_and_a_warning()
    {
        RunResult r = Bookings("""
            "columns": "ts=Arrival,arrival_date=Arrival,booking_date=Booked,departure_date=Departure"
            """);

        Assert.Equal("B1,,", Rows()[0]);
        Assert.Contains(r.Warnings, w => w.StartsWith("derive.nights: some values of 'arrival_date' cannot be read as a date", StringComparison.Ordinal)
                                         && w.Contains("date_order", StringComparison.Ordinal));
        Assert.DoesNotContain(r.Warnings, w => w.Contains("2026", StringComparison.Ordinal));
    }

    [Fact]
    public void A_time_column_without_a_name_of_its_own_gives_a_warning()
    {
        RunResult r = Bookings("""
            "columns": "ts=Arrival,booking_date=Booked,departure_date=Departure", "date_order": "dmy"
            """);

        Assert.Equal(["B1,,", "B2,,", "B3,,"], Rows());
        Assert.Contains(r.Warnings, w => w.StartsWith("derive.nights: no row has the field 'arrival_date'", StringComparison.Ordinal));
        Assert.Contains(r.Warnings, w => w.StartsWith("derive.lead_time: no row has the field 'arrival_date'", StringComparison.Ordinal));
        Assert.Equal(2, r.Warnings.Count(w => w.StartsWith("derive.", StringComparison.Ordinal)));
    }

    private static void AssertDay(ParseConfig parse, string text, string? day)
    {
        bool read = new DayReader(parse).TryRead(text, out DateOnly d);
        Assert.Equal(day, read ? d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    private RunResult Bookings(string settings)
    {
        string path = _fx.Input("bookings.csv");
        File.WriteAllText(path,
            "Id,Booked,Arrival,Departure\n" +
            "B1,27/10/2026,01/11/2026,02/11/2026\n" +
            "B2,26/10/2026,13/11/2026,15/11/2026\n" +
            "B3,29/10/2026,28/11/2026,03/12/2026\n");
        var wf = _fx.Workflow("""{ "kind": "file" }""",
            $$"""{ "parser": "csv", "settings": { {{settings}} } }""",
            attributes: """[ "Id" ]""",
            extra: """
                ,
                "derive": [
                  { "name": "nights", "dateDiffDays": { "from": "arrival_date", "to": "departure_date" } },
                  { "name": "lead_time", "dateDiffDays": { "from": "booking_date", "to": "arrival_date" } }
                ]
                """);
        return _fx.Run(wf, [path]);
    }

    /// <summary>Id, nights and lead_time of each row.</summary>
    private string[] Rows() =>
        [.. _fx.CsvTable().Select(r => $"{r["Id"]},{r["nights"]},{r["lead_time"]}").Order(StringComparer.Ordinal)];
}
