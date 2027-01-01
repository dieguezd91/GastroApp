using System.Globalization;
using GastroApp.Shared.Pos;

namespace GastroApp.Tests;

public class PosFormatTests
{
    [Theory]
    [InlineData("")]
    [InlineData("es-AR")]
    public void TypedAmounts_ReadTheSame_WhateverTheHostCulture(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            foreach (var (text, expected) in new[] { ("2,5", 2.5m), ("2.5", 2.5m), (" 1500 ", 1500m), ("0.125", 0.125m), ("0,125", 0.125m), ("1500,50", 1500.5m), ("-1", -1m) })
            {
                Assert.True(PosFormat.TryParseDecimal(text, out var value), text);
                Assert.Equal(expected, value);
            }
            foreach (var text in new[] { "", "abc", "1.500", "1.500,50", "1,500.50", "1.500.000", "1,2,3" })
                Assert.False(PosFormat.TryParseDecimal(text, out _), text);

            Assert.True(PosFormat.TryParseDecimal(PosFormat.InputText(1234.125m), out var again));
            Assert.Equal("600", PosFormat.InputText(600.0000m));
            Assert.Equal(1234.125m, again);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("15000", 15000)]
    [InlineData("15.000", 15000)]
    [InlineData("$ 1.500.000", 1500000)]
    [InlineData("15.000,50", 15000.50)]
    [InlineData("1500,5", 1500.5)]
    [InlineData("12.5", 12.5)]
    [InlineData("0.125", 0.125)]
    public void TypedMoney_ReadsThousandsTheArgentineWay(string text, double expected)
    {
        Assert.True(PosFormat.TryParseMoney(text, out var value));
        Assert.Equal((decimal)expected, value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("mil")]
    [InlineData("1.50.0")]
    [InlineData("1,500.50")]
    public void TypedMoney_RejectsWhatItCannotRead(string text) => Assert.False(PosFormat.TryParseMoney(text, out _));

    [Fact]
    public void LikelyCash_CoversTheAmountWithRoundFigures()
    {
        Assert.Equal([6000m, 10000m, 20000m], PosFormat.LikelyCash(5800m));
        Assert.Equal([33000m, 35000m, 40000m], PosFormat.LikelyCash(32500.5m));
        Assert.Empty(PosFormat.LikelyCash(20000m));
    }

    [Fact]
    public void MoneyText_IsReadBackAsTheSameAmount()
    {
        foreach (var amount in new[] { 0m, 950m, 15000m, 1234567.5m, 0.05m })
        {
            Assert.True(PosFormat.TryParseMoney(PosFormat.MoneyText(amount), out var again));
            Assert.Equal(amount, again);
        }
    }
}
