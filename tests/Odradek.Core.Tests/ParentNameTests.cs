using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

/// <summary>Campo de filiação recebia o sobrenome (ou o nome inteiro) do candidato.</summary>
public class ParentNameTests
{
    [Theory]
    [InlineData("Sobrenome da mãe", true)]
    [InlineData("Nome do pai *", true)]
    [InlineData("Nome completo da mãe", true)]
    [InlineData("Mother's maiden name", true)]
    [InlineData("Sobrenome materno", true)]
    [InlineData("Sobrenome*", false)]
    [InlineData("Nome(s)*", false)]
    [InlineData("País", false)]
    public void Parent_name_fields_are_recognised(string label, bool expected)
    {
        Assert.Equal(expected, SensitiveFields.IsParentName(label));
        Assert.Equal(expected, SensitiveFields.NeedsOwnAnswer(new PageElement("f0e3", "text", label)));
    }
}
