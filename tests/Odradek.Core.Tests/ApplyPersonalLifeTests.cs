using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

public class ApplyPersonalLifeTests
{
    [Theory]
    [InlineData("Qual seu estado civil? Tem filhos? *")]
    [InlineData("Qual cidade você nasceu? *")]
    [InlineData("Cidade natal *")]
    [InlineData("Qual seu país de origem? *")]
    [InlineData("Possui alguma enfermidade? Faz uso de medicação controlada? *")]
    [InlineData("Qual o seu endereço e com quem mora? *")]
    public void Personal_life_is_only_yours(string label) =>
        Assert.True(SensitiveFields.NeedsOwnAnswer(new PageElement("f0e1", "text", label, "text", true, "", null, "", false, false)));

    [Theory]
    [InlineData("Cidade *")]
    [InlineData("Estado")]
    [InlineData("Endereço de residência (País)")]
    [InlineData("Experience in the health industry")]
    public void Ordinary_fields_are_not(string label) => Assert.False(SensitiveFields.IsPersonalLife(label));
}
