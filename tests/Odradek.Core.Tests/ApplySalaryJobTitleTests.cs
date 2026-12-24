using Odradek.Core.Apply;
using Xunit;

namespace Odradek.Core.Tests;

/// <summary>
/// Vaga 2503 (PROAUTO, Quickin): o título "VAGA EXTESIVA A PESSOAS COM DEFICIÊNCIA" entra no texto da pergunta de salário e a deixava com cara de
/// pergunta de deficiência; a resposta salva "Não" ia para o campo de pretensão salarial.
/// </summary>
public class ApplySalaryJobTitleTests
{
    private static readonly ApplyJob Job = new(2503, 160, "ANALISTA DE OPERAÇÕES | VAGA EXTESIVA A PESSOAS COM DEFICIÊNCIA", "PROAUTO", "https://x", "");

    [Fact]
    public void The_job_title_in_the_salary_question_is_not_a_personal_category()
    {
        var question = new ApplyAnswers((_, _) => Task.FromResult(("", "")), []) { Job = Job }
            .QuestionText(new PageElement("f1", "text", "Pretensão salarial *", Required: true));
        Assert.Contains("DEFICIÊNCIA", question);
        Assert.Null(SensitiveFields.PersonalCategory(question));
        Assert.Equal("disability", SensitiveFields.PersonalCategory("Você tem alguma deficiência?"));
    }

    [Fact]
    public async Task A_saved_disability_answer_never_fills_the_salary_field()
    {
        var answers = new ApplyAnswers((_, _) => Task.FromResult(("3000", "gemini/x")), [(1, ApplyStore.PersonalKey("disability"), "Não")]) { Job = Job };
        var (answered, open) = await answers.ResolveAsync([new PageElement("f1", "text", "Pretensão salarial *", Required: true)], "Vaga: X", CancellationToken.None);
        Assert.Empty(answered);
        Assert.Single(open);
    }
}

public class TalentPoolPageTests
{
    private const string Title = "ANALISTA DE OPERAÇÕES | VAGA EXTESIVA A PESSOAS COM DEFICIÊNCIA";

    [Fact]
    public void The_companys_talent_pool_form_is_not_the_application_of_the_job()
    {
        var pool = new PageSnapshot("https://proauto.quickin.io/talentos", "Cadastre-se no nosso banco de talentos", "Cadastre-se no nosso banco de talentos Dados gerais", [], []);
        var job = new PageSnapshot("https://proauto.quickin.io/jobs/1", Title, $"{Title} DETALHES CANDIDATAR-SE Dados gerais", [], []);
        Assert.True(PageDetectors.TalentPool(pool, Title));
        Assert.False(PageDetectors.TalentPool(job, Title));
    }
}
