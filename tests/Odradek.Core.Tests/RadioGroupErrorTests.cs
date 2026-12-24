using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

/// <summary>Vaga 2626 (Indeed/CLAM): "esquema vacinal" não traz asterisco; o site só recusa com "Escolha uma opção para continuar." depois do Continuar.</summary>
public class RadioGroupErrorTests
{
    private const string Question = "Você possui o esquema vacinal atualizado para as seguintes vacinas (Hepatite B: 3 doses, Febre Amarela: 1 dose e Antitetânica: 1 dose nos últimos 10 anos)?";

    private static PageElement Vaccine(string error = "") => new("f0e21", "radio", Question, "radio", Options: ["Sim", "Não"], Error: error);

    [Fact]
    public async Task A_radio_group_the_site_refuses_is_asked_even_without_an_asterisk()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("MISSING: vacinas", "gemini/test")), []);
        var (answered, open) = await answers.ResolveAsync([Vaccine("Escolha uma opção para continuar.")], "Vaga: Desenvolvedor Pleno", default);
        Assert.Empty(answered);
        var question = Assert.Single(open);
        Assert.True(question.Required);
        Assert.Equal(["Sim", "Não"], question.Options);
    }

    [Fact]
    public async Task A_held_answer_selects_the_option_on_a_later_attempt_of_the_same_run()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("MISSING: vacinas", "gemini/test")), []);
        answers.AddUserAnswers(new Dictionary<string, string> { [Question] = "Sim" });
        var (answered, open) = await answers.ResolveAsync([Vaccine("Escolha uma opção para continuar.")], "Vaga: Desenvolvedor Pleno", default);
        Assert.Empty(open);
        var item = Assert.Single(answered);
        Assert.Equal("choose", item.Action.Op);
        Assert.Equal("Sim", item.Action.Value);
    }
}
