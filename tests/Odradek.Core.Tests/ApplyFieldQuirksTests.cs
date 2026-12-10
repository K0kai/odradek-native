using Odradek.Core.Apply;
using Xunit;

namespace Odradek.Core.Tests;

/// <summary>Campos que a página trata de um jeito próprio: máscara de centavos (Segsat/Peixe 30) e autocompletar que exige a opção da lista.</summary>
public class ApplyFieldQuirksTests
{
    [Theory]
    [InlineData("15,00", "1500", true)]      // a máscara leu 1500 como centavos
    [InlineData("1.500,00", "1500", false)]  // com os centavos escritos, o valor está certo
    [InlineData("1500", "1500", false)]      // campo sem máscara
    [InlineData("1.500", "1500", false)]     // separador de milhar, sem casas decimais
    [InlineData("R$ 15,00", "1500", true)]
    [InlineData("15,00", "15,00", false)]    // o valor pretendido já tinha casas decimais
    [InlineData("15,00", "1.500", true)]     // inteiro com separador de milhar também passa pela máscara de centavos
    [InlineData("15.00", "1500", true)]      // máscara com ponto decimal
    public void CentsMisread_catches_a_whole_number_read_as_cents(string current, string intended, bool expected) =>
        Assert.Equal(expected, ActionValidator.CentsMisread(current, intended));

    [Theory]
    [InlineData("text", "text", "1500", true)]
    [InlineData("text", "tel", "1500", false)]
    [InlineData("text", "email", "1500", false)]
    [InlineData("text", "text", "1.500", true)]
    [InlineData("text", "text", "1500,00", false)]
    [InlineData("text", "text", "11274578612", false)] // mais de nove dígitos: documento, não valor
    [InlineData("combobox", "combobox", "1500", false)]
    public void MayBeMasked_only_short_whole_numbers_in_plain_text_fields(string kind, string type, string value, bool expected) =>
        Assert.Equal(expected, ActionValidator.MayBeMasked(new PageElement("f0e1", kind, "Qualquer rótulo", type), value));

    // As variações de campo de valor: sem máscara, só inteiro, centavos (antes e depois da correção).
    [Theory]
    [InlineData("1500", "1500", true)]        // sem máscara ou só inteiro: fica como está
    [InlineData("1.500", "1500", true)]       // milhar sem centavos
    [InlineData("1.500,00", "1500", true)]    // máscara de centavos acertada
    [InlineData("15,00", "1500", false)]      // máscara de centavos lendo 1500 como 15,00
    [InlineData("150,00", "1500", false)]
    public void AmountMatches_accepts_the_intended_value_with_or_without_cents(string current, string intended, bool expected) =>
        Assert.Equal(expected, ActionValidator.AmountMatches(current, intended));

    [Theory]
    [InlineData("1500", "1500")]
    [InlineData("1.500", "1500")]
    [InlineData("1,500", "1500")]
    [InlineData("1500,00", null)]
    [InlineData("15,5", null)]
    [InlineData("abc", null)]
    public void WholeAmount_reads_only_whole_numbers(string value, string? expected) =>
        Assert.Equal(expected, ActionValidator.WholeAmount(value));

    [Theory]
    [InlineData("www.linkedin.com/in/", "https://www.linkedin.com/in/k0kai", "k0kai")]
    [InlineData("linkedin.com/in/", "https://www.linkedin.com/in/k0kai/", "k0kai/")]
    [InlineData("https://", "https://www.linkedin.com/in/k0kai", "www.linkedin.com/in/k0kai")]
    [InlineData("www.linkedin.com/in/", "k0kai", "k0kai")]                                 // já vem só o que falta
    [InlineData("R$", "1500", "1500")]                                                     // prefixo curto que não é endereço
    [InlineData("", "https://www.linkedin.com/in/k0kai", "https://www.linkedin.com/in/k0kai")]
    [InlineData("www.github.com/", "https://www.linkedin.com/in/k0kai", "https://www.linkedin.com/in/k0kai")] // não começa pelo prefixo
    public void FitPrefix_drops_what_the_field_already_shows(string prefix, string value, string expected) =>
        Assert.Equal(expected, ActionValidator.FitPrefix(new PageElement("f0e1", "text", "URL", Prefix: prefix), value));

    [Fact]
    public void Blockers_include_a_field_with_an_error_even_without_an_asterisk()
    {
        var page = new PageSnapshot("https://x.test/", "t", "", [
            new PageElement("f0e1", "combobox", "Áreas de interesse", Error: "Campo obrigatório"),
            new PageElement("f0e2", "text", "Bairro"),
            new PageElement("f0e3", "text", "Nome", Required: true)], []);
        Assert.Equal(["f0e1", "f0e3"], ActionValidator.Blockers(page).Select(e => e.Id));
    }

    [Theory]
    [InlineData("Selecione uma cidade da lista", true)]
    [InlineData("Please select a city from the list", true)]
    [InlineData("Escolha uma opção", true)]
    [InlineData("Campo obrigatório", false)]
    [InlineData("E-mail inválido", false)]
    [InlineData("", false)]
    public void AsksListChoice_recognizes_the_message(string error, bool expected) =>
        Assert.Equal(expected, ActionValidator.AsksListChoice(error));
}
