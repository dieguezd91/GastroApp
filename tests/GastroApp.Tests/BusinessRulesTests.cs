using GastroApp.Models;

namespace GastroApp.Tests;

public class BusinessRulesTests
{
    [Theory]
    [InlineData("  Mi-Local-1  ", "mi-local-1")]
    [InlineData("ab", "ab")]
    [InlineData("cafe-central-2026", "cafe-central-2026")]
    public void NormalizeSlug_ReturnsTrimmedLowercase_WhenValid(string input, string expected)
    {
        Assert.Equal(expected, BusinessRules.NormalizeSlug(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a")]
    [InlineData("-local")]
    [InlineData("local-")]
    [InlineData("mi--local")]
    [InlineData("mi_local")]
    [InlineData("mi local")]
    public void NormalizeSlug_Throws_WhenInvalid(string? input)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => BusinessRules.NormalizeSlug(input));
        Assert.Equal("Ingresá un identificador válido para el negocio (solo letras minúsculas, números y guiones).", ex.Message);
    }

    [Fact]
    public void NormalizeSlug_Throws_WhenExceedsMaxLength()
    {
        var tooLong = new string('a', 65);
        var ex = Assert.Throws<InvalidOperationException>(() => BusinessRules.NormalizeSlug(tooLong));
        Assert.Equal("Ingresá un identificador válido para el negocio (solo letras minúsculas, números y guiones).", ex.Message);
    }

    [Theory]
    [InlineData("  Suc-Norte-2 ", "suc-norte-2")]
    [InlineData("principal", "principal")]
    public void NormalizeBranchCode_ReturnsTrimmedLowercase_WhenValid(string input, string expected)
    {
        Assert.Equal(expected, BusinessRules.NormalizeBranchCode(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("-suc")]
    [InlineData("suc-")]
    [InlineData("suc--1")]
    [InlineData("suc_1")]
    public void NormalizeBranchCode_Throws_WhenInvalid(string? input)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => BusinessRules.NormalizeBranchCode(input));
        Assert.Equal("Ingresá un código válido para la sucursal (solo letras minúsculas, números y guiones).", ex.Message);
    }

    [Fact]
    public void NormalizeBranchCode_Throws_WhenExceedsMaxLength()
    {
        var tooLong = new string('b', 33);
        var ex = Assert.Throws<InvalidOperationException>(() => BusinessRules.NormalizeBranchCode(tooLong));
        Assert.Equal("Ingresá un código válido para la sucursal (solo letras minúsculas, números y guiones).", ex.Message);
    }

    [Fact]
    public void NormalizeNamesAndAddress_ValidateTrimAndLengths()
    {
        Assert.Equal("La Esquina", BusinessRules.NormalizeBusinessName("  La Esquina  "));
        Assert.Equal("Casa central", BusinessRules.NormalizeBranchName("  Casa central "));
        Assert.Equal(string.Empty, BusinessRules.NormalizeAddress("   "));
        Assert.Equal("Av. Rivadavia 1234", BusinessRules.NormalizeAddress("  Av. Rivadavia 1234 "));

        var bizEx = Assert.Throws<InvalidOperationException>(() => BusinessRules.NormalizeBusinessName("  "));
        Assert.Equal("Ingresá el nombre del negocio.", bizEx.Message);
        Assert.Throws<InvalidOperationException>(() => BusinessRules.NormalizeBusinessName(new string('x', 121)));

        var branchEx = Assert.Throws<InvalidOperationException>(() => BusinessRules.NormalizeBranchName(""));
        Assert.Equal("Ingresá el nombre de la sucursal.", branchEx.Message);
        Assert.Throws<InvalidOperationException>(() => BusinessRules.NormalizeBranchName(new string('x', 121)));

        var addrEx = Assert.Throws<InvalidOperationException>(() => BusinessRules.NormalizeAddress(new string('a', 251)));
        Assert.Equal("La dirección de la sucursal no puede superar los 250 caracteres.", addrEx.Message);
    }

    [Fact]
    public void ValidateTaxCondition_AndOptionalCuit_EnforceDomainRules()
    {
        Assert.Null(BusinessRules.ValidateTaxCondition(null));
        Assert.Equal(TaxCondition.Monotributista, BusinessRules.ValidateTaxCondition(TaxCondition.Monotributista));

        var taxEx = Assert.Throws<InvalidOperationException>(() => BusinessRules.ValidateTaxCondition((TaxCondition)99));
        Assert.Equal("Elegí una condición frente al IVA válida.", taxEx.Message);

        Assert.Equal(string.Empty, BusinessRules.NormalizeOptionalCuit(null));
        Assert.Equal(string.Empty, BusinessRules.NormalizeOptionalCuit("   "));
        Assert.Equal("30712345671", BusinessRules.NormalizeOptionalCuit(" 30-71234567-1 "));

        var cuitEx = Assert.Throws<InvalidOperationException>(() => BusinessRules.NormalizeOptionalCuit("30-71234567-9"));
        Assert.Equal("El CUIT no es válido.", cuitEx.Message);
    }
}
