using GastroApp.Services;

namespace GastroApp.Tests;

public class TextSearchTests
{
    [Theory]
    [InlineData("Café Latte", "cafe", true)]
    [InlineData("Cafe Latte", "CAFÉ", true)]
    [InlineData("Ñoquis", "noquis", true)]
    [InlineData("Té verde", "cafe", false)]
    [InlineData("Té verde", "", true)]
    public void Search_IgnoresAccentsAndCase(string text, string query, bool expected) =>
        Assert.Equal(expected, TextSearch.Matches(text, query));
}
