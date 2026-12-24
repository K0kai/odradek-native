using Odradek.Core.Apply;
using Xunit;

namespace Odradek.Core.Tests;

/// <summary>
/// Vaga 2159 (Quickin): a resposta passou de 1000 caracteres, o site mostrou "Não deve ser maior que 1000 caracteres" e o agente nem viu o erro,
/// nem encurtou. O rótulo dos campos (um &lt;label&gt; sem "for" cinco níveis acima do campo) também saiu como "input-v-0-80".
/// </summary>
public class ApplyLengthLimitTests
{
    [Theory]
    [InlineData("Não deve ser maior que 1000 caracteres", 1000)]
    [InlineData("O texto não pode exceder 2.500 caracteres", 2500)]
    [InlineData("Must be no more than 500 characters", 500)]
    [InlineData("Máximo de 300 caracteres", 300)]
    [InlineData("Informe um número válido", null)]
    [InlineData("", null)]
    public void The_limit_is_read_from_the_error_the_site_shows(string error, int? expected) =>
        Assert.Equal(expected, ActionValidator.LengthLimit(error));

    [Fact]
    public void A_longer_answer_is_cut_on_the_last_whole_sentence()
    {
        var text = string.Join(" ", Enumerable.Repeat("Uma frase completa e curta.", 60));
        var fitted = ActionValidator.FitLength(text, 1000);
        Assert.True(fitted.Length <= 1000);
        Assert.EndsWith("curta.", fitted);
        Assert.Equal("curta", ActionValidator.FitLength("curta", 1000));
    }

    [Fact]
    public void An_answer_without_sentences_is_cut_on_a_word()
    {
        var fitted = ActionValidator.FitLength(string.Join(" ", Enumerable.Repeat("palavra", 200)), 100);
        Assert.True(fitted.Length <= 100);
        Assert.EndsWith("palavra", fitted);
    }

    [Fact]
    public void The_rejected_answer_is_asked_again_with_the_limit()
    {
        var element = new PageElement("f0e3", "textarea", "Você já desenvolveu aplicações mobile híbridas?", Required: true,
            Value: new string('x', 300), Error: "Não deve ser maior que 1000 caracteres");
        var prompt = ApplyAnswers.BuildQuestion(element, element.Label, "Vaga: X");
        Assert.Contains("at most 1000 characters", prompt);
        Assert.Contains("at most 900 characters", prompt);
    }
}
