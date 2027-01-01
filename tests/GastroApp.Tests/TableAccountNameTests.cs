using GastroApp.Models;

namespace GastroApp.Tests;

public class TableAccountNameTests
{
    [Theory]
    [InlineData("3", "Mesa 3")]
    [InlineData("Barra", "Barra")]
    [InlineData("Mesa 4", "Mesa 4")]
    [InlineData("", "")]
    public void DisplayName_SaysMesaWhenTheNameIsJustANumber(string name, string expected) =>
        Assert.Equal(expected, TableAccount.DisplayName(name));
}
