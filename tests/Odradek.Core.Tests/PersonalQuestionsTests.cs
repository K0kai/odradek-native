using Dapper;
using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

/// <summary>Perguntas pessoais (gênero, sexo, orientação, raça...): só o usuário responde, uma vez, e a resposta vale em qualquer site.</summary>
public class PersonalQuestionsTests
{
    private static readonly string[] SexOptions = ["Masculino", "Feminino", "Prefiro não declarar"];

    private static PageElement Radio(string label, params string[] options) => new("f0e1", "radio", label, Options: options);

    private sealed class Spy
    {
        public int Calls;
        public Task<(string, string)> Ask(string question, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(("Masculino", "gemini/test"));
        }
    }

    private static async Task<(List<ApplyAnswers.Answered> Answered, List<OpenQuestion> Open)> Resolve(Spy spy, IReadOnlyList<(long, string, string)> saved, PageElement element)
        => await new ApplyAnswers(spy.Ask, saved, allowConsent: true).ResolveAsync([element], "job", default);

    // ------------------------------------------------------------ a classificação

    [Theory]
    [InlineData("Qual o seu gênero?", "gender")]
    [InlineData("Gender", "gender")]
    [InlineData("Qual o seu sexo?", "sex")]
    [InlineData("Sex", "sex")]
    [InlineData("Qual a sua orientação sexual?", "sexual_orientation")]
    [InlineData("What is your sexual orientation?", "sexual_orientation")]
    [InlineData("Qual a sua raça/cor?", "race")]
    [InlineData("Race/ethnicity", "race")]
    [InlineData("Qual a sua religião?", "religion")]
    [InlineData("Você é pessoa com deficiência (PcD)?", "disability")]
    [InlineData("Qual o seu gênero? Opcional Selecione... Cisgênero Transgênero Não binário Prefiro não declarar", "gender")]
    [InlineData("Qual a sua orientação sexual? Opcional Selecione... Heterossexual Homossexual Bissexual", "sexual_orientation")]
    public void The_personal_category_comes_from_the_question(string label, string category) =>
        Assert.Equal(category, SensitiveFields.PersonalCategory(label));

    [Theory]
    [InlineData("Gênero textual do contrato")]
    [InlineData("Gender pay gap policy")]
    [InlineData("Nome completo")]
    [InlineData("Cidade onde mora")]
    [InlineData("Qual o seu nível de inglês?")]
    [InlineData("Data Privacy Policy")]
    [InlineData("Quantos anos de experiência você tem?")]
    public void Other_questions_are_not_personal(string label) => Assert.Null(SensitiveFields.PersonalCategory(label));

    // ------------------------------------------------------------ a resolução

    [Fact]
    public async Task Without_a_saved_answer_the_question_goes_to_the_user_and_the_assistant_is_never_asked()
    {
        var spy = new Spy();
        var (answered, open) = await Resolve(spy, [], Radio("Qual o seu sexo?", SexOptions));
        Assert.Empty(answered);
        var question = Assert.Single(open);
        Assert.True(question.Required); // para a execução: pergunta uma vez, mesmo com o campo opcional
        Assert.Equal(SexOptions, question.Options);
        Assert.Equal(0, spy.Calls);
    }

    [Fact]
    public async Task A_general_answer_saved_on_another_site_fills_the_field_without_the_assistant()
    {
        var spy = new Spy();
        var (answered, open) = await Resolve(spy, [(1, "personal:sex", "Masculino")], Radio("Sexo", SexOptions));
        Assert.Empty(open);
        var item = Assert.Single(answered);
        Assert.Equal(("choose", "Masculino", "user"), (item.Action.Op, item.Action.Value, item.Source));
        Assert.Equal(0, spy.Calls);
    }

    [Fact]
    public async Task A_saved_answer_that_is_not_among_this_sites_options_asks_again_with_these_options()
    {
        var spy = new Spy();
        var (answered, open) = await Resolve(spy, [(1, "personal:sex", "Masculino")], Radio("Qual o seu sexo?", "Homem", "Mulher", "Prefiro não informar"));
        Assert.Empty(answered);
        Assert.Equal(["Homem", "Mulher", "Prefiro não informar"], Assert.Single(open).Options);
        Assert.Equal(0, spy.Calls);
    }

    [Fact]
    public async Task The_answer_saved_for_the_exact_question_still_wins()
    {
        var spy = new Spy();
        var (answered, _) = await Resolve(spy, [(1, "personal:sex", "Feminino"), (2, "Qual o seu sexo?", "Prefiro não declarar")], Radio("Qual o seu sexo?", SexOptions));
        Assert.Equal("Prefiro não declarar", Assert.Single(answered).Action.Value);
    }

    [Fact]
    public async Task One_category_does_not_answer_another()
    {
        var spy = new Spy();
        var (answered, open) = await Resolve(spy, [(1, "personal:gender", "Masculino")], Radio("Qual o seu sexo?", SexOptions));
        Assert.Empty(answered);
        Assert.Single(open);
    }

    [Fact]
    public async Task An_answer_given_with_the_page_open_is_reused_by_the_same_subject_elsewhere()
    {
        var spy = new Spy();
        var answers = new ApplyAnswers(spy.Ask, [], allowConsent: true);
        answers.AddUserAnswers(new Dictionary<string, string> { ["Qual a sua raça/cor?"] = "Parda" });
        var (answered, open) = await answers.ResolveAsync([Radio("Raça", "Branca", "Preta", "Parda")], "job", default);
        Assert.Empty(open);
        Assert.Equal("Parda", Assert.Single(answered).Action.Value);
        Assert.Equal(0, spy.Calls);
    }

    [Fact]
    public async Task Questions_that_are_not_personal_still_reach_the_assistant()
    {
        var spy = new Spy();
        var (answered, _) = await Resolve(spy, [], Radio("Qual o seu nível de inglês?", "Masculino", "Básico"));
        Assert.Equal(1, spy.Calls);
        Assert.Single(answered);
    }

    // ------------------------------------------------------------ o que fica salvo

    [Fact]
    public void Saving_a_personal_answer_also_saves_the_general_one_without_duplicating_it()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        store.SaveUserAnswer("Qual o seu sexo? Opcional", "Masculino");
        store.SaveUserAnswer("Sexo", "Feminino");

        var saved = store.UserAnswers();
        Assert.Equal(3, saved.Count); // as duas redações e a geral
        Assert.Equal("Feminino", Assert.Single(saved, a => a.Question == "personal:sex").Answer);
    }

    [Fact]
    public void Other_answers_do_not_create_a_general_row_and_general_rows_are_not_offered_to_the_ai_as_facts()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        store.SaveUserAnswer("Earliest start date", "Imediato");
        Assert.DoesNotContain(store.UserAnswers(), a => a.Question.StartsWith("personal:"));

        store.SaveUserAnswer("Qual o seu gênero?", "Prefiro não declarar");
        var facts = ApplyProfile.Facts(new Dictionary<string, string>(), store.UserAnswers());
        Assert.Contains(facts, f => f.Label.Contains("Qual o seu gênero?"));
        Assert.DoesNotContain(facts, f => f.Label.Contains("personal:"));
    }

    // ------------------------------------------------------------ perguntas incomuns: nunca salvas

    private const string RgQuestion = "1. Para fins cadastrais, qual seu número de RG, nome completo da mãe e pai? * (Digite sua resposta aqui)";
    private const string PayQuestion = "2. Qual seu salário atual e benefícios (valor em carteira e por fora, valor do VA/VR, valor pago pelo plano de saúde e bônus anual)? Contrato CLT, PJ ou Cooperado? E qual senioridade (JR/PL/SR)? * (Digite sua resposta aqui)";

    [Theory]
    [InlineData(RgQuestion)]
    [InlineData(PayQuestion)]
    [InlineData("Qual o seu RG?")]
    [InlineData("Nome completo da mãe")]
    [InlineData("Nome do pai")]
    [InlineData("Filiação")]
    [InlineData("Mother's full name")]
    [InlineData("What is your current salary?")]
    public void Unusual_one_vacancy_questions_are_recognized(string label) => Assert.True(SensitiveFields.IsOneOff(label));

    [Theory]
    [InlineData("Qual a sua pretensão salarial?")]
    [InlineData("Qual o seu nível de inglês?")]
    [InlineData("Qual o seu gênero?")]
    [InlineData("Earliest start date")]
    [InlineData("Nome completo")]
    [InlineData("Organização onde trabalhou")]
    [InlineData("Quais benefícios você busca?")]
    public void Common_questions_are_not_one_off(string label) => Assert.False(SensitiveFields.IsOneOff(label));

    [Fact]
    public void Unusual_questions_start_unchecked_and_the_ordinary_ones_checked()
    {
        Assert.False(ApplyStore.SaveByDefault(RgQuestion));
        Assert.False(ApplyStore.SaveByDefault(PayQuestion));
        Assert.True(ApplyStore.SaveByDefault("Earliest start date"));
        Assert.True(ApplyStore.SaveByDefault("Qual a sua pretensão salarial?"));
    }

    [Fact]
    public void Without_a_choice_the_unusual_answers_are_not_saved_and_the_ordinary_ones_are()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        var id = store.Enqueue(t.AddJob())!.Value;
        store.SetState(id, ApplyStates.Question, "3 perguntas");
        store.Answer(id, new Dictionary<string, string> { [RgQuestion] = "20502825, NULL, NULL", [PayQuestion] = "0, Desempregado,", ["Earliest start date"] = "Imediato" });
        Assert.Equal("Earliest start date", Assert.Single(store.SavedAnswers()).Question);
    }

    [Fact]
    public void The_users_choice_decides_what_is_saved_in_either_direction()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        var id = store.Enqueue(t.AddJob())!.Value;
        store.SetState(id, ApplyStates.Question, "2 perguntas");
        // Marcou "salvar" no RG (começa desmarcado) e desmarcou na data de início (começa marcado).
        store.Answer(id, new Dictionary<string, string> { [RgQuestion] = "20502825", ["Earliest start date"] = "Imediato" }, notSaved: new HashSet<string> { "Earliest start date" });
        Assert.Equal(RgQuestion, Assert.Single(store.SavedAnswers()).Question);
    }

    [Fact]
    public void An_answer_that_is_not_saved_lives_in_memory_only_and_serves_every_attempt_of_the_run_until_it_finishes()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        var id = store.Enqueue(t.AddJob())!.Value;
        store.SetState(id, ApplyStates.Question, "2 perguntas");
        store.Answer(id, new Dictionary<string, string> { ["Earliest start date"] = "Imediato", ["Nome do gato"] = "Mia" }, notSaved: new HashSet<string> { "Nome do gato" }); // a execução não espera: recomeça
        Assert.Equal(ApplyStates.Pending, store.Get(id)!.State);
        Assert.DoesNotContain(store.SavedAnswers(), a => a.Question == "Nome do gato");

        var held = ApplyRuntime.UnsavedFor(id);
        Assert.Equal("Mia", Assert.Single(held).Value); // só a que não foi salva
        // A execução recomeça a cada pergunta nova: uma segunda tentativa ainda tem a resposta, e a próxima resposta soma à anterior.
        Assert.Equal("Mia", Assert.Single(ApplyRuntime.UnsavedFor(id)).Value);
        store.SetState(id, ApplyStates.Question, "1 pergunta");
        store.Answer(id, new Dictionary<string, string> { ["Pretensão (vaga)"] = "3000" }, notSaved: new HashSet<string> { "Pretensão (vaga)" });
        var both = ApplyRuntime.UnsavedFor(id);
        Assert.Equal(2, both.Count);
        Assert.Equal("Mia", both["Nome do gato"]);
        ApplyRuntime.ForgetUnsaved(id);
        Assert.Empty(ApplyRuntime.UnsavedFor(id)); // terminada, esquecida
    }

    [Fact]
    public void Saved_answers_can_be_listed_and_deleted_one_by_one_or_all_together()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        store.SaveUserAnswer("Earliest start date", "Imediato");
        store.SaveUserAnswer("Qual o seu gênero?", "Prefiro não declarar"); // também grava a geral
        var all = store.SavedAnswers();
        Assert.Equal(3, all.Count);
        Assert.Single(all, a => a.IsGeneral && a.Question == "personal:gender");
        Assert.Equal("Imediato", all.Single(a => a.Question == "Earliest start date").Answer);

        Assert.True(store.DeleteSavedAnswer(all.Single(a => a.Question == "Earliest start date").Id));
        Assert.False(store.DeleteSavedAnswer(999_999));
        Assert.Equal(2, store.SavedAnswers().Count);
        Assert.Equal(2, store.DeleteAllSavedAnswers());
        Assert.Empty(store.SavedAnswers());
    }

    [Fact]
    public void Deleting_saved_answers_never_touches_what_the_assistant_cached()
    {
        using var t = new TempDb();
        var store = new ApplyStore(t.Db);
        using (var connection = t.Db.Open())
            connection.Execute("INSERT INTO ai_answer_cache(question_norm,question_raw,kind,answer,provider,model,hits,created_at,updated_at) VALUES('q','Q','ai','A','gemini','m',0,'x','x')");
        store.SaveUserAnswer("Earliest start date", "Imediato");
        store.DeleteAllSavedAnswers();
        using var check = t.Db.Open();
        Assert.Equal(1, check.ExecuteScalar<long>("SELECT COUNT(*) FROM ai_answer_cache WHERE provider='gemini'"));
    }

    [Fact]
    public async Task A_held_unusual_answer_fills_the_field_of_the_restarted_run_without_the_assistant()
    {
        var spy = new Spy();
        var answers = new ApplyAnswers(spy.Ask, [], allowConsent: true);
        answers.AddUserAnswers(new Dictionary<string, string> { [RgQuestion] = "20502825, NULL, NULL" });
        var (answered, open) = await answers.ResolveAsync([new PageElement("f0e3", "textarea", RgQuestion)], "job", default);
        Assert.Equal("20502825, NULL, NULL", Assert.Single(answered).Answer);
        Assert.Empty(open);
        Assert.Equal(0, spy.Calls);
    }
}
