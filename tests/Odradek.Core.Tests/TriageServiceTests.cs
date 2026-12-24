using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Ai;
using Odradek.Core.Data;
using Odradek.Core.Engines;
using Odradek.Core.Queue;

namespace Odradek.Core.Tests;

/// <summary>Triagem completa sobre um banco temporário, com a IA simulada por <see cref="FakeAiHandler"/> (nenhuma chamada de rede).</summary>
public class TriageServiceTests : IDisposable
{
    private static readonly JsonObject Profiles = Load("resume_profile_cases.json");
    private static readonly JsonObject Assess = Load("assessment_cases.json");
    private readonly TempDb _temp = new();

    public void Dispose() => _temp.Dispose();

    private static JsonObject Load(string name) => (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", name)))!;
    private static JsonObject Case(string name) => Assess["cases"]!.AsArray().OfType<JsonObject>().Single(c => c["name"]!.GetValue<string>() == name);

    private void SeedResumes(bool analyzed = true, bool portfolio = true)
    {
        using var c = _temp.Db.Open();
        foreach (var (lang, profile, text) in new[] { ("pt", "profile_pt", "resume_pt"), ("en", "profile_en", "resume_en") })
            c.Execute(
                "INSERT INTO resumes(language,stored_path,file_sha256,analysis_summary,extracted_text,profile_json,profile_version,created_at,updated_at) VALUES(@lang,'x','sha',@summary,@text,@profile,'2','x','x')",
                new { lang, summary = analyzed ? $"Resumo {lang}" : "", text = Profiles[text]!.GetValue<string>(), profile = Profiles[profile]!.ToJsonString() });
        if (portfolio)
        {
            var snapshot = new JsonObject { ["pt"] = Profiles["portfolio"]!.DeepClone(), ["en"] = Profiles["portfolio"]!.DeepClone() };
            new SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["portfolio_profile_json"] = snapshot.ToJsonString(), ["portfolio_text"] = "" });
        }
    }

    private long AddJob(string language = "pt", string location = "Remoto, Brasil", string url = "https://jobs.example.test/1", string source = "test",
        string extra = "", string filter = "", string status = "review")
    {
        var main = Case("main_approved_no_objection")["job"]!;
        using var c = _temp.Db.Open();
        return c.ExecuteScalar<long>(
            @"INSERT INTO jobs(source,title,company,location,description,url,first_seen_at,status,fingerprint,language,search_filter_id,search_remote)
              VALUES(@source,@title,'Empresa Teste',@location,@description,@url,'2026-11-20T12:00:00+00:00',@status,hex(randomblob(8)),@language,@filter,'1') RETURNING id",
            new { source, title = main["title"]!.GetValue<string>(), location, description = main["description"]!.GetValue<string>() + extra, url, status, language, filter });
    }

    private static (AiClient Client, FakeAiHandler Handler) Ai(Action<FakeAiHandler> script)
    {
        var handler = new FakeAiHandler();
        script(handler);
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        return (new AiClient(new HttpClient(handler), null, null, options), handler);
    }

    private static void Approved(FakeAiHandler h, string objections = "{\"objections\":[]}") =>
        h.Gemini(Case("main_approved_no_objection")["raw_assess"]!.ToJsonString()).Gemini(objections).Gemini("Prezados, segue minha candidatura.");

    private string Scalar(string sql, object? args = null)
    {
        using var c = _temp.Db.Open();
        return c.ExecuteScalar<string?>(sql, args) ?? "";
    }

    [Fact]
    public async Task Approved_job_with_a_contact_email_becomes_worth_with_a_letter_and_sends_nothing()
    {
        SeedResumes();
        var id = AddJob(extra: "<p>Envie o currículo para rh@empresa-teste.example</p>");
        new SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["auto_cover_letter"] = "1" });
        var (client, handler) = Ai(h => Approved(h));
        var progress = new List<string>();
        var result = await new TriageService(_temp.Db, client, _ => "TEST-KEY").ProcessAutoJobAsync(id, progress.Add);

        Assert.True(result == $"vaga {id}: vale a pena olhar — e-mail de contato detectado, aguardando sua confirmação (score 85)", result + " | " + Scalar("SELECT reason FROM ai_decisions WHERE job_id=@id", new { id }));
        Assert.Equal(3, handler.Requests.Count); // auditoria, revisão cética, carta
        Assert.Equal("worth", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.StartsWith("Vale a pena olhar (score 85/100). E-mail de contato detectado (rh@empresa-teste.example).", Scalar("SELECT notes FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("Prezados, segue minha candidatura.", Scalar("SELECT body FROM cover_letters WHERE job_id=@id", new { id }));
        Assert.Equal("manual", Scalar("SELECT apply_channel FROM ai_decisions WHERE job_id=@id", new { id }));
        Assert.Equal("0", Scalar("SELECT COUNT(*) FROM applications"));
        Assert.Equal("85", Scalar("SELECT match_score FROM ai_decisions WHERE job_id=@id", new { id }));
        Assert.Equal("v2.2", Scalar("SELECT scoring_version FROM ai_decisions WHERE job_id=@id", new { id }));
        Assert.Equal("pt", Scalar("SELECT resume_language FROM ai_decisions WHERE job_id=@id", new { id }));
        Assert.Contains(progress, p => p.StartsWith("Decisão: APROVADA · score 85/100 · trilha core · CV pt · modelo gemini/"));
        Assert.Contains(_temp.Changes, c => c is JobsChanged j && j.Ids.Contains(id));

        // O assessment gravado é o que o Python calcula para as mesmas respostas da IA.
        var stored = JsonNode.Parse(Scalar("SELECT assessment_json FROM ai_decisions WHERE job_id=@id", new { id }))!;
        Assert.Equal(Case("main_approved_no_objection")["expected"]!["assessment"]!["decision"]!["score"]!.GetValue<int>(), stored["decision"]!["score"]!.GetValue<int>());
        Assert.Equal("v2.2", stored["version"]!.GetValue<string>());
    }

    [Fact]
    public async Task Approved_job_without_auto_cover_letter_skips_the_letter_call_and_still_routes_the_job()
    {
        SeedResumes();
        var id = AddJob(extra: "<p>Envie o currículo para rh@empresa-teste.example</p>");
        var (client, handler) = Ai(h => h.Gemini(Case("main_approved_no_objection")["raw_assess"]!.ToJsonString()).Gemini("{\"objections\":[]}"));
        var progress = new List<string>();
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id, progress.Add);
        Assert.StartsWith($"vaga {id}: vale a pena olhar — e-mail de contato detectado", result);
        Assert.Equal(2, handler.Requests.Count); // auditoria e revisão cética; sem carta
        Assert.Equal("worth", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("0", Scalar("SELECT COUNT(*) FROM cover_letters WHERE job_id=@id", new { id }));
        Assert.Contains("Gere a carta, revise e confirme", Scalar("SELECT notes FROM jobs WHERE id=@id", new { id }));
        Assert.Contains(progress, p => p.StartsWith("Carta não gerada (sob demanda)"));
    }

    [Fact]
    public async Task Job_without_a_contact_email_and_without_a_letter_still_records_the_blocked_application()
    {
        SeedResumes();
        var id = AddJob();
        var (client, _) = Ai(h => h.Gemini(Case("main_approved_no_objection")["raw_assess"]!.ToJsonString()).Gemini("{\"objections\":[]}"));
        await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id);
        Assert.Equal("blocked|none", Scalar("SELECT status||'|'||channel FROM applications WHERE job_id=@id", new { id }));
        Assert.Equal("", Scalar("SELECT COALESCE(cover_letter_id,'') FROM applications WHERE job_id=@id", new { id }));
    }

    [Fact]
    public async Task Title_on_the_blocklist_is_ignored_before_any_ai_call()
    {
        SeedResumes();
        var id = AddJob();
        using (var c = _temp.Db.Open()) c.Execute("UPDATE jobs SET title='Pizzaiolo - Belo Horizonte' WHERE id=@id", new { id });
        var (client, handler) = Ai(_ => { });
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id);
        Assert.Equal($"vaga {id}: título bloqueado", result);
        Assert.Equal("ignored", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("Título bloqueado: pizzaiolo.", Scalar("SELECT notes FROM jobs WHERE id=@id", new { id }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Job_without_a_contact_email_records_a_blocked_application_and_waits_for_the_extension()
    {
        SeedResumes();
        var id = AddJob();
        var (client, _) = Ai(h => Approved(h));
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id);
        Assert.Equal($"vaga {id}: vale a pena olhar — Nenhum e-mail de contato encontrado na vaga.", result);
        Assert.Equal("worth", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("blocked|none", Scalar("SELECT status||'|'||channel FROM applications WHERE job_id=@id", new { id }));
    }

    [Fact]
    public async Task LinkedIn_job_goes_to_worth_looking_for_manual_application()
    {
        SeedResumes();
        var id = AddJob(url: "https://www.linkedin.com/jobs/view/123", source: "linkedin");
        new SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["auto_cover_letter"] = "1" });
        var (client, _) = Ai(h => Approved(h));
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id);
        Assert.Equal($"vaga {id}: vale a pena olhar (LinkedIn, score 85)", result);
        Assert.Contains("Vaga do LinkedIn — carta preparada.", Scalar("SELECT notes FROM jobs WHERE id=@id", new { id }));
    }

    // Nota alta, tudo atendido, e a recusa vindo só do tempo de experiência: a vaga vai para "Vale a pena olhar" (quem decide é
    // o candidato), não para o lixo. Antes, um bloqueio de local ou de experiência descartava a vaga sozinho.
    [Fact]
    public async Task A_high_score_blocked_only_by_experience_goes_to_worth_looking()
    {
        SeedResumes();
        var id = AddJob();
        var raw = (JsonObject)Case("main_approved_no_objection")["raw_assess"]!.DeepClone();
        ((JsonObject)raw["stated"]!)["min_years"] = 12.0; // acima dos 10,5 anos do currículo sintético
        var nice = ((JsonArray)raw["matches"]!).OfType<JsonObject>().Single(m => m["requirement_id"]!.GetValue<string>() == "Q4");
        nice["status"] = "met";
        nice["evidence_ids"] = new JsonArray("S6");
        nice["resume_quote"] = "Kubernetes";
        var (client, handler) = Ai(h => h.Gemini(raw.ToJsonString()));
        new SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["auto_apply_browser"] = "1" });
        var progress = new List<string>();
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id, progress.Add);

        Assert.StartsWith($"vaga {id}: vale a pena olhar — ressalva de local/experiência (score ", result);
        Assert.Single(handler.Requests); // sem revisão cética: reprovada no passo A
        Assert.Equal("worth", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.StartsWith("Vale a pena olhar (score ", Scalar("SELECT notes FROM jobs WHERE id=@id", new { id }));
        Assert.Contains("Ressalva de local/tempo de experiência (experiência exigida 12+ anos", Scalar("SELECT notes FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("manual", Scalar("SELECT apply_channel FROM ai_decisions WHERE job_id=@id", new { id }));
        Assert.Equal("0", Scalar("SELECT should_apply FROM ai_decisions WHERE job_id=@id", new { id }));
        Assert.Equal("0", Scalar("SELECT COUNT(*) FROM cover_letters"));
        // Não entra na fila da candidatura automática: a vaga espera a decisão do usuário.
        Assert.Equal("0", Scalar("SELECT COUNT(*) FROM apply_runs WHERE job_id=@id", new { id }));
    }

    [Fact]
    public async Task A_verified_blocker_from_the_skeptic_discards_the_job_without_writing_a_letter()    {
        SeedResumes();
        var id = AddJob();
        var skeptic = Case("main_blocker")["raw_skeptic"]!.ToJsonString();
        var (client, handler) = Ai(h => h.Gemini(Case("main_blocker")["raw_assess"]!.ToJsonString()).Gemini(skeptic));
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id);
        Assert.Equal($"IA descartou vaga {id} (85/100)", result);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("ignored", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.StartsWith("IA: score 85/100. ", Scalar("SELECT notes FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("0", Scalar("SELECT COUNT(*) FROM cover_letters"));
        Assert.Equal("0", Scalar("SELECT should_apply FROM ai_decisions WHERE job_id=@id", new { id }));
    }

    private static string AsChat(string content) =>
        new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["content"] = content }, ["finish_reason"] = "stop" }) }.ToJsonString();

    // Um modelo de reserva pode errar (já descartou vaga boa sem fazer a auditoria). Descarte dele é provisório: a vaga fica em análise
    // e a fila repete só com o provedor principal, que confirma ou desfaz.
    [Fact]
    public async Task A_discard_by_a_reserve_provider_is_provisional_and_only_the_primary_confirms_it()
    {
        SeedResumes();
        var id = AddJob();
        var blocker = Case("main_blocker");
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, AsChat(blocker["raw_assess"]!.ToJsonString()))
            .Reply(503, "{}").Reply(200, AsChat(blocker["raw_skeptic"]!.ToJsonString()));
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        var mistral = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true, UseForDecisions = true }, "M"); // os de reserva vêm sem decisões por padrão
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [mistral]);
        var service = new TriageService(_temp.Db, client, _ => "k");

        var first = await Assert.ThrowsAsync<AiUnavailableException>(() => service.ProcessAutoJobAsync(id));
        Assert.Contains("provisório", first.Message);
        Assert.Equal("review", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.StartsWith("Descarte provisório de mistral/", Scalar("SELECT notes FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("mistral", Scalar("SELECT provider FROM ai_decisions WHERE job_id=@id", new { id }));

        // Segunda passada: só o Gemini é chamado (a reserva fica de fora) e o descarte dele vale.
        var again = new FakeAiHandler().Gemini(blocker["raw_assess"]!.ToJsonString()).Gemini(blocker["raw_skeptic"]!.ToJsonString());
        var primaryOnly = new AiClient(new HttpClient(again), null, null, options, () => [mistral]);
        var progress = new List<string>();
        var result = await new TriageService(_temp.Db, primaryOnly, _ => "k").ProcessAutoJobAsync(id, progress.Add);
        Assert.Equal($"IA descartou vaga {id} (85/100)", result);
        Assert.Equal("ignored", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.All(again.Requests, r => Assert.Equal("generativelanguage.googleapis.com", r.Host));
        Assert.Contains(progress, p => p.StartsWith("Descarte anterior feito por modelo de reserva"));
    }

    // Nota muito baixa dispensa a confirmação: o descarte de reserva abaixo do limite já vale (padrão 40; aqui 90 para usar o caso de 85 pontos).
    [Fact]
    public async Task A_reserve_discard_below_the_final_score_is_final_without_waiting_for_the_primary()
    {
        SeedResumes();
        var id = AddJob();
        new SettingsStore(_temp.Db).Set("triage_reserve_final_below", "90");
        var blocker = Case("main_blocker");
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, AsChat(blocker["raw_assess"]!.ToJsonString())).Reply(503, "{}").Reply(200, AsChat(blocker["raw_skeptic"]!.ToJsonString()));
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        var mistral = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true, UseForDecisions = true }, "M");
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [mistral]);
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id);
        Assert.Equal($"IA descartou vaga {id} (85/100)", result);
        Assert.Equal("ignored", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("mistral", Scalar("SELECT provider FROM ai_decisions WHERE job_id=@id", new { id }));
    }

    // triage_final_providers: o descarte de um reserva liberado vale em qualquer nota, mesmo com o limite geral em 0 (todos esperando).
    [Fact]
    public async Task A_discard_by_a_provider_listed_as_final_is_final_at_any_score()
    {
        SeedResumes();
        var id = AddJob();
        new SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["triage_reserve_final_below"] = "0", ["triage_final_providers"] = "mistral" });
        var blocker = Case("main_blocker");
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, AsChat(blocker["raw_assess"]!.ToJsonString())).Reply(503, "{}").Reply(200, AsChat(blocker["raw_skeptic"]!.ToJsonString()));
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        var mistral = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true, UseForDecisions = true }, "M");
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [mistral]);
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id);
        Assert.Equal($"IA descartou vaga {id} (85/100)", result);
        Assert.Equal("ignored", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("mistral", Scalar("SELECT provider FROM ai_decisions WHERE job_id=@id", new { id }));
    }

    [Fact]
    public async Task A_provisional_reserve_discard_and_its_confirmation_wait_without_pausing_the_whole_queue()
    {
        SeedResumes();
        var id = AddJob();
        new SettingsStore(_temp.Db).Set("triage_reserve_final_below", "0"); // nenhum descarte de reserva é definitivo
        var blocker = Case("main_blocker");
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, AsChat(blocker["raw_assess"]!.ToJsonString())).Reply(503, "{}").Reply(200, AsChat(blocker["raw_skeptic"]!.ToJsonString()));
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        var mistral = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true, UseForDecisions = true }, "M");
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [mistral]);
        var service = new TriageService(_temp.Db, client, _ => "k");
        var provisional = await Assert.ThrowsAsync<AiUnavailableException>(() => service.ProcessAutoJobAsync(id));
        Assert.False(provisional.PausesQueue);

        // Agora só o principal pode confirmar, e ele está sem cota: o item espera, e a fila das vagas novas segue.
        var quota = new FakeAiHandler().Reply(429, "{}").Reply(429, "{}");
        var down = new AiClient(new HttpClient(quota), null, null, options, () => [mistral]);
        var confirming = await Assert.ThrowsAsync<AiUnavailableException>(() => new TriageService(_temp.Db, down, _ => "k").ProcessAutoJobAsync(id));
        Assert.False(confirming.PausesQueue);

        // Já uma vaga nova que nenhum provedor consegue julgar é o caso em que pausar o tipo faz sentido.
        var fresh = AddJob(url: "https://jobs.example.test/fresh");
        var outage = new FakeAiHandler().Reply(429, "{}").Reply(429, "{}");
        var none = new AiClient(new HttpClient(outage), null, null, options, () => [mistral]);
        var all = await Assert.ThrowsAsync<AiUnavailableException>(() => new TriageService(_temp.Db, none, _ => "k").ProcessAutoJobAsync(fresh));
        Assert.True(all.PausesQueue);
    }

    // Com o Gemini sem cota do dia, a confirmação diz até quando esperar e, nas voltas seguintes, nem chama o Gemini.
    [Fact]
    public async Task A_confirmation_with_the_primary_out_of_daily_quota_waits_for_the_reset_without_calling_it_again()
    {
        SeedResumes();
        var id = AddJob();
        new SettingsStore(_temp.Db).Set("triage_reserve_final_below", "0");
        var blocker = Case("main_blocker");
        var handler = new FakeAiHandler().Reply(503, "{}").Reply(200, AsChat(blocker["raw_assess"]!.ToJsonString())).Reply(503, "{}").Reply(200, AsChat(blocker["raw_skeptic"]!.ToJsonString()));
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        var mistral = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true, UseForDecisions = true }, "M");
        await Assert.ThrowsAsync<AiUnavailableException>(() => new TriageService(_temp.Db, new AiClient(new HttpClient(handler), null, null, options, () => [mistral]), _ => "k").ProcessAutoJobAsync(id));

        var daily = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "gemini-429-daily.json"));
        var quota = new FakeAiHandler().Reply(429, daily);
        var service = new TriageService(_temp.Db, new AiClient(new HttpClient(quota), null, null, options, () => [mistral]), _ => "k");
        var first = await Assert.ThrowsAsync<AiUnavailableException>(() => service.ProcessAutoJobAsync(id));
        Assert.False(first.PausesQueue);
        Assert.InRange(first.RetryAfter!.Value.TotalSeconds, 9000, 9330);
        Assert.Single(quota.Requests);

        var second = await Assert.ThrowsAsync<AiUnavailableException>(() => service.ProcessAutoJobAsync(id));
        Assert.False(second.PausesQueue);
        Assert.NotNull(second.RetryAfter);
        Assert.StartsWith("Aguardando o gemini", second.Message);
        Assert.Single(quota.Requests); // nenhum pedido novo
        Assert.Equal("review", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
    }

    [Fact]
    public async Task Uncertain_language_blocks_the_job_before_any_ai_call()
    {
        SeedResumes();
        var id = AddJob(language: "unknown");
        var (client, handler) = Ai(_ => { });
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id);
        Assert.Equal($"vaga {id}: Idioma incerto; a IA não vai escolher um currículo por suposição.", result);
        Assert.Equal("blocked", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Without_an_analyzed_resume_the_job_is_blocked()
    {
        SeedResumes(analyzed: false);
        var id = AddJob();
        var (client, handler) = Ai(_ => { });
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id);
        Assert.Equal($"vaga {id}: Faça upload e análise de pelo menos um currículo antes da triagem automática.", result);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Excluded_region_is_ignored_without_calling_the_ai()
    {
        SeedResumes();
        var id = AddJob(location: "Bengaluru, India");
        var (client, handler) = Ai(_ => { });
        var result = await new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id);
        Assert.Equal($"vaga {id}: região excluída", result);
        Assert.Equal("ignored", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("Região excluída: local da vaga na Índia (Bengaluru, India).", Scalar("SELECT notes FROM jobs WHERE id=@id", new { id }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Missing_api_key_surfaces_as_ai_unavailable_so_the_queue_retries_and_leaves_the_job_untouched()
    {
        SeedResumes();
        var id = AddJob();
        var (client, handler) = Ai(_ => { });
        var ex = await Assert.ThrowsAsync<AiUnavailableException>(() => new TriageService(_temp.Db, client, _ => "").ProcessAutoJobAsync(id));
        Assert.Equal("Configure a chave da API de IA para ativar o julgamento automático.", ex.Message);
        Assert.Equal("review", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Letter_failure_blocks_the_job_but_keeps_the_decision()
    {
        SeedResumes();
        var id = AddJob();
        new SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["auto_cover_letter"] = "1" });
        var (client, _) = Ai(h => h.Gemini(Case("main_approved_no_objection")["raw_assess"]!.ToJsonString()).Gemini("{\"objections\":[]}").Gemini("   ").Gemini("   "));
        // Carta vazia em todos os modelos é falha de IA (a fila repete depois), não um bloqueio definitivo da vaga.
        var ex = await Assert.ThrowsAsync<AiResponseException>(() => new TriageService(_temp.Db, client, _ => "k").ProcessAutoJobAsync(id));
        Assert.Contains("nenhum modelo respondeu", ex.Message);
        Assert.NotEqual("blocked", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.Equal("1", Scalar("SELECT COUNT(*) FROM ai_decisions WHERE job_id=@id", new { id }));
    }

    [Fact]
    public async Task Removed_job_is_a_noop_and_the_queue_handler_wires_the_payload()
    {
        SeedResumes();
        var (client, _) = Ai(_ => { });
        var service = new TriageService(_temp.Db, client, _ => "k");
        var lines = new List<string>();
        var result = await service.ApplyHandler(new QueueJob(1, "job_apply", new JsonObject { ["job_id"] = 9999 }, lines.Add), CancellationToken.None);
        Assert.Equal("vaga removida", result);
        Assert.Equal(["Vaga #9999 não existe mais; nada a fazer"], lines);
        await Assert.ThrowsAsync<NonRetryableException>(() => service.ApplyHandler(new QueueJob(1, "job_apply", [], _ => { }), CancellationToken.None));
    }

    [Fact]
    public async Task Cover_letter_prompt_carries_the_facts_summary_bridges_and_never_leaks_the_key()
    {
        SeedResumes();
        var id = AddJob(status: "new");
        new SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["candidate_name"] = "Ana Exemplo", ["candidate_facts_pt"] = "Prefere remoto." });
        var (client, handler) = Ai(h => h.Gemini("Carta pronta."));
        var letterId = await new TriageService(_temp.Db, client, _ => "SECRET-KEY-999").CreateCoverLetterAsync(id, "pt", ["Suporte interno ← atendimento"]);
        var prompt = handler.Requests[0].Body["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("cover letter in Portuguese", prompt);
        Assert.Contains("Candidate name: Ana Exemplo", prompt);
        Assert.Contains("Prefere remoto.", prompt);
        Assert.Contains("- Suporte interno ← atendimento", prompt);
        Assert.Contains("Resume analysis summary (authoritative; do not invent beyond this):\nResumo pt", prompt);
        Assert.Contains(TriageService.ExperiencePriorityRule, prompt);
        Assert.DoesNotContain("<p>", prompt);
        Assert.DoesNotContain("SECRET-KEY-999", prompt);
        Assert.Equal("prepared", Scalar("SELECT status FROM jobs WHERE id=@id", new { id }));
        Assert.Equal(letterId.ToString(), Scalar("SELECT id FROM cover_letters WHERE job_id=@id", new { id }));
        // Regerar substitui a carta em vez de duplicar.
        var (client2, _) = Ai(h => h.Gemini("Segunda versão."));
        Assert.Equal(letterId, await new TriageService(_temp.Db, client2, _ => "k").CreateCoverLetterAsync(id, "pt"));
        Assert.Equal("Segunda versão.", Scalar("SELECT body FROM cover_letters WHERE job_id=@id", new { id }));
    }

    [Theory]
    [InlineData("sec-123", "transferable")]
    [InlineData("tr-9", "transferable")]
    [InlineData("main-1", "core")]
    [InlineData("", "core")]
    [InlineData(null, "core")]
    public void Secondary_filter_ids_use_the_transferable_track(string? filter, string track) => Assert.Equal(track, TriageService.JobTrack(filter));

    // ---------------------------------------------------------------- medição em sombra

    private long AddPrimaryDecision(long jobId, bool approved, int score)
    {
        using var c = _temp.Db.Open();
        return c.ExecuteScalar<long>("INSERT INTO ai_decisions(job_id, decided_at, match_score, should_apply, letter_required, reason, provider, model) VALUES(@jobId,'2026-12-01T00:00:00+00:00',@score,@approved,0,'x','gemini','g') RETURNING id",
            new { jobId, score, approved = approved ? 1 : 0 });
    }

    private (ShadowService Shadow, FakeAiHandler Handler) ShadowSetup(string providers, params string[] replies)
    {
        SeedResumes();
        new SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["ai_shadow_providers"] = providers });
        var handler = new FakeAiHandler();
        foreach (var reply in replies) handler.Reply(200, AsChat(reply));
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        var mistral = new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true }, "M");
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [mistral]);
        return (new ShadowService(_temp.Db, client, new TriageService(_temp.Db, client, _ => "k")), handler);
    }

    [Fact]
    public async Task Shadow_measurement_records_the_reserve_decision_next_to_the_primary_one_and_changes_nothing_else()
    {
        var id = AddJob();
        AddPrimaryDecision(id, approved: true, score: 91);
        var (shadow, handler) = ShadowSetup("mistral", Case("main_approved_no_objection")["raw_assess"]!.ToJsonString(), "{\"objections\":[]}");

        Assert.True(await shadow.StepAsync(default));
        Assert.Equal(2, handler.Requests.Count); // auditoria e revisão cética
        Assert.Equal("review", Scalar("SELECT status FROM jobs WHERE id=@id", new { id })); // a vaga não muda
        Assert.Equal("1", Scalar("SELECT COUNT(*) FROM ai_decisions WHERE job_id=@id", new { id })); // nem as decisões reais
        Assert.Equal("mistral|91|1|", Scalar("SELECT provider||'|'||reference_score||'|'||reference_apply||'|'||error FROM ai_shadow WHERE job_id=@id", new { id }));
        Assert.Equal("1", Scalar("SELECT should_apply FROM ai_shadow WHERE job_id=@id", new { id }));
        Assert.False(await shadow.StepAsync(default)); // a mesma vaga não é medida de novo
    }

    [Fact]
    public async Task Shadow_measurement_is_off_without_providers_and_waits_while_the_queue_is_working()
    {
        var id = AddJob();
        AddPrimaryDecision(id, approved: false, score: 20);
        var (off, handlerOff) = ShadowSetup("");
        Assert.False(await off.StepAsync(default));
        Assert.Empty(handlerOff.Requests);

        new SettingsStore(_temp.Db).Set("ai_shadow_providers", "mistral");
        using (var c = _temp.Db.Open())
            c.Execute("INSERT INTO queue_jobs(kind, payload, status, next_run_at, expires_at, created_at, updated_at) VALUES('job_apply','{}','running','x','x','x','x')");
        Assert.False(await off.StepAsync(default));
        Assert.Empty(handlerOff.Requests);
    }

    [Fact]
    public async Task Shadow_measurement_also_waits_for_queued_and_retrying_items_but_not_for_held_ones()
    {
        var id = AddJob();
        AddPrimaryDecision(id, approved: true, score: 91);
        var (shadow, handler) = ShadowSetup("mistral", Case("main_approved_no_objection")["raw_assess"]!.ToJsonString(), "{\"objections\":[]}");
        using (var c = _temp.Db.Open())
            c.Execute("INSERT INTO queue_jobs(kind, payload, status, next_run_at, expires_at, created_at, updated_at) VALUES('job_apply','{}','pending','2026-12-21T16:30:00+00:00','x','x','x')");
        Assert.False(await shadow.StepAsync(default)); // na fila ou esperando a repetição
        Assert.Empty(handler.Requests);
        using (var c = _temp.Db.Open())
            c.Execute("UPDATE queue_jobs SET next_run_at=@held", new { held = QueuePause.HeldAt });
        Assert.True(await shadow.StepAsync(default)); // parado por você: não segura a medição
    }

    [Fact]
    public async Task A_provider_that_is_unavailable_is_recorded_and_paused_instead_of_hammered()
    {
        AddPrimaryDecision(AddJob(), approved: false, score: 20);
        AddPrimaryDecision(AddJob(url: "https://jobs.example.test/2"), approved: false, score: 20);
        SeedResumes();
        new SettingsStore(_temp.Db).SetMany(new Dictionary<string, string> { ["ai_shadow_providers"] = "mistral" });
        var handler = new FakeAiHandler().Reply(429, "{}").Reply(429, "{}").Reply(429, "{}");
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        var client = new AiClient(new HttpClient(handler), null, null, options, () => [new AiProviderRuntime(AiProviders.Preset("mistral")! with { Enabled = true }, "M")]);
        var shadow = new ShadowService(_temp.Db, client, new TriageService(_temp.Db, client, _ => "k"));

        Assert.True(await shadow.StepAsync(default));
        Assert.NotEqual("", Scalar("SELECT error FROM ai_shadow"));
        var calls = handler.Requests.Count;
        Assert.False(await shadow.StepAsync(default)); // em pausa
        Assert.Equal(calls, handler.Requests.Count);
    }

    [Fact]
    public async Task The_daily_limit_caps_how_many_jobs_a_provider_measures()
    {
        AddPrimaryDecision(AddJob(), approved: true, score: 80);
        var (shadow, _) = ShadowSetup("mistral", Case("main_approved_no_objection")["raw_assess"]!.ToJsonString(), "{\"objections\":[]}");
        new SettingsStore(_temp.Db).Set("ai_shadow_daily_limit", "1");
        AddPrimaryDecision(AddJob(url: "https://jobs.example.test/2"), approved: true, score: 80);
        Assert.True(await shadow.StepAsync(default));
        Assert.False(await shadow.StepAsync(default)); // 1 por dia
    }

    [Fact]
    public void The_report_measures_agreement_recall_offset_and_what_each_score_cut_would_do()
    {
        var id = AddJob();
        using (var c = _temp.Db.Open())
        {
            void Row(int score, int apply, int refScore, int refApply, string error = "") =>
                c.Execute(@"INSERT INTO ai_shadow(job_id, provider, model, created_at, seconds, match_score, should_apply, reference_provider, reference_score, reference_apply, error)
                            VALUES(@id,'codex','m','x',10,@score,@apply,'gemini',@refScore,@refApply,@error)", new { id, score = error.Length > 0 ? (int?)null : score, apply = error.Length > 0 ? (int?)null : apply, refScore, refApply, error });
            Row(80, 1, 90, 1); Row(60, 0, 85, 1); Row(30, 0, 80, 1); // 3 aprovadas pelo principal: 1 mantida, 1 por pouco, 1 abaixo do piso
            Row(55, 0, 40, 0); Row(20, 0, 10, 0); Row(75, 1, 50, 0); // 3 descartadas: 1 aprovação a mais
            Row(0, 0, 70, 1, error: "429");
        }
        var stats = ShadowReport.Build(_temp.Db).Single();
        Assert.Equal(7, stats.Jobs);
        Assert.Equal(6, stats.Answered);
        Assert.Equal(1, stats.Errors);
        Assert.Equal(1, stats.ApprovedKept);
        Assert.Equal(3, stats.ReferenceApproved);
        Assert.Equal(1, stats.FalseApprovals);
        Assert.Equal(1, stats.ApprovedBelowFloor);
        Assert.Equal(3 / 6.0, stats.Agreement, 6);
        Assert.Equal((-10 - 25 - 50) / 3.0, stats.OffsetOnApproved, 6);
        var cut60 = stats.Cuts.Single(x => x.Cut == 60);
        Assert.Equal((2, 3, 1, 3), (cut60.ApprovedKept, cut60.ReferenceApproved, cut60.DiscardedPassed, cut60.ReferenceDiscarded));
        Assert.Contains("concordância 50%", ShadowReport.Line(stats));
    }
}
