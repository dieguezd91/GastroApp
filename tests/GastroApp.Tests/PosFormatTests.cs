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
}
