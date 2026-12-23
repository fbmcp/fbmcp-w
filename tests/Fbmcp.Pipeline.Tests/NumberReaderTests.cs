// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using Fbmcp.Pipeline.Segments;

namespace Fbmcp.Pipeline.Tests;

/// <summary>fbmcp-w and fbmcp-c hold the same number pattern: change both, with the same cases.</summary>
public sealed class NumberReaderTests
{
    [Theory]
    // Decimal point.
    [InlineData(false, "1,050.50", 1050.5)]
    [InlineData(false, "$1,234.56", 1234.56)]
    [InlineData(false, "-€42.50", -42.5)]
    [InlineData(false, "€-42.50", -42.5)]
    [InlineData(false, "100 €", 100)]
    [InlineData(false, "1,050.50 EUR", 1050.5)]
    [InlineData(false, "CHF 12", 12)]
    [InlineData(false, "100EUR", 100)]
    [InlineData(true, "12,5EUR", 12.5)]
    [InlineData(false, "12.5%", 12.5)]
    [InlineData(false, "1.5e-2", 0.015)]
    [InlineData(false, "0.5", 0.5)]
    [InlineData(false, ".5", 0.5)]
    [InlineData(false, "0", 0)]
    [InlineData(false, "1.050", 1.05)]
    // Decimal comma.
    [InlineData(true, "1.050,50", 1050.5)]
    [InlineData(true, "1 050,50", 1050.5)]
    [InlineData(true, "1\u00a0050,50 €", 1050.5)]
    [InlineData(true, "1\u202f050,50\u00a0€", 1050.5)]
    [InlineData(true, "€ 1.050,50", 1050.5)]
    [InlineData(true, "1,5", 1.5)]
    [InlineData(true, "1.050", 1050)]
    [InlineData(true, "-1.234.567,89", -1234567.89)]
    [InlineData(true, "1.250.000.000", 1250000000)]
    public void Numbers_and_numbers_with_a_currency_are_read(bool comma, string text, double expected)
    {
        Assert.True(NumberReader.TryRead(Encoding.UTF8.GetBytes(text), comma, out double value));
        Assert.Equal(expected, value, 9);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "$")]
    [InlineData(false, "EUR")]
    [InlineData(false, "1,5")]
    [InlineData(false, "1.050,50")]
    [InlineData(false, "00123")]
    [InlineData(false, "007.5")]
    [InlineData(false, "12E4")]
    [InlineData(false, "12 rooms")]
    [InlineData(false, "100-")]
    [InlineData(false, "(100)")]
    [InlineData(false, "$100 €")]
    [InlineData(false, "€12%")]
    [InlineData(false, "12.")]
    [InlineData(false, "192.168.100.200")]
    [InlineData(false, "01.05.2024")]
    [InlineData(false, "NaN")]
    [InlineData(true, "1,050.50")]
    [InlineData(true, "192.168.100.200")]
    [InlineData(true, "192.168.1.10")]
    [InlineData(true, "1.5")]
    [InlineData(true, "0.050")]
    [InlineData(true, "1.050 000")]
    [InlineData(true, "+30 210 123 456")]
    [InlineData(true, "01.05.2024")]
    [InlineData(true, "1,2,3")]
    public void Anything_else_stays_text(bool comma, string text) =>
        Assert.False(NumberReader.TryRead(Encoding.UTF8.GetBytes(text), comma, out _));

    [Theory]
    [InlineData("100-")]
    [InlineData("(1,250.00)")]
    public void Accounting_negatives_are_said_and_stay_text(string text)
    {
        var hints = new DecimalHints(["amount"], decimalComma: false);

        hints.Look(0, Encoding.UTF8.GetBytes(text));

        Assert.Contains("a negative number is written -100", Assert.Single(hints.Warnings()), StringComparison.Ordinal);
    }
}
