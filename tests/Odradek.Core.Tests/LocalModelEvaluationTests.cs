using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Dapper;
using Odradek.Core.Ai;
using Odradek.Core.Candidate;
using Odradek.Core.Data;
using Odradek.Core.Engines;
using Xunit.Abstractions;

namespace Odradek.Core.Tests;

/// <summary>
/// Mede quanto um modelo concorda com as decisões que o Gemini já tomou na triagem: serve para escolher quais modelos entram na cadeia. Fica
/// desligado: só roda com <c>ODRADEK_EVAL_DB</c> (cópia do banco, nunca o banco real) e <c>ODRADEK_EVAL_SAMPLE</c> (JSON com job_id,
/// should_apply, score, filter). <c>ODRADEK_EVAL_PROVIDER</c> escolhe o provedor (padrão ollama; os de nuvem usam a chave guardada no app),
/// <c>ODRADEK_EVAL_MODEL</c> o modelo (padrão odradek-local), <c>ODRADEK_EVAL_LIMIT</c> quantas vagas, <c>ODRADEK_EVAL_PARALLEL</c> quantas ao
/// mesmo tempo (padrão 1) e <c>ODRADEK_EVAL_OUT</c> recebe o CSV e o resumo.
/// </summary>
public sealed class LocalModelEvaluationTests(ITestOutputHelper output)
{
    private sealed class Sample
    {
        public long job_id { get; set; }
        public bool should_apply { get; set; }
        public int score { get; set; }
        public string? filter { get; set; }
        public string? group { get; set; }
    }

    private sealed record Row(long JobId, string Group, bool GeminiApply, int GeminiScore, bool? LocalApply, int? LocalScore, double Seconds, string Error);

    [Fact]
    public async Task Local_model_agrees_with_the_decisions_gemini_already_made()
    {
        var dbPath = Environment.GetEnvironmentVariable("ODRADEK_EVAL_DB");
        var samplePath = Environment.GetEnvironmentVariable("ODRADEK_EVAL_SAMPLE");
        if (string.IsNullOrWhiteSpace(dbPath) || string.IsNullOrWhiteSpace(samplePath)) return; // avaliação manual, desligada por padrão
        var provider = Environment.GetEnvironmentVariable("ODRADEK_EVAL_PROVIDER") is { Length: > 0 } p ? p : "ollama";
        var model = Environment.GetEnvironmentVariable("ODRADEK_EVAL_MODEL") is { Length: > 0 } m ? m : "odradek-local";
        var limit = int.TryParse(Environment.GetEnvironmentVariable("ODRADEK_EVAL_LIMIT"), out var n) ? n : int.MaxValue;
        var parallel = int.TryParse(Environment.GetEnvironmentVariable("ODRADEK_EVAL_PARALLEL"), out var par) && par > 0 ? par : 1;
        var samples = JsonSerializer.Deserialize<List<Sample>>(File.ReadAllText(samplePath))!.Take(limit).ToList();

        var preset = AiProviders.Preset(provider) ?? throw new InvalidOperationException($"Provedor desconhecido: {provider}");
        var key = preset.Local ? "ollama" : preset.Cli ? "cli" : SecretStore.Get(AiProviders.SecretName(provider));
        if (key.Length == 0) throw new InvalidOperationException($"Sem chave guardada para {provider}.");
        var calibrate = Environment.GetEnvironmentVariable("ODRADEK_EVAL_CALIBRATE") is { Length: > 0 } c ? c == "1" : preset.Calibrate; // 1 liga e 0 desliga, para medir o efeito da calibração
        var runtime = new AiProviderRuntime(preset with { Enabled = true, Models = [model], Calibrate = calibrate }, key);
        var timeoutSeconds = preset.Local ? 900 : preset.Cli ? 300 : 240;

        var db = new Database(dbPath);
        var ai = new AiClient(AiClient.CreateHttp(), null, null, new AiClientOptions { RetryDelays = [] }, () => [runtime]);
        var triage = new TriageService(db, ai, _ => "");
        var cfg = new SettingsStore(db).All();
        var gate = new SemaphoreSlim(parallel);
        var finished = 0;
        async Task<Row> RunAsync(Sample sample)
        {
            await gate.WaitAsync();
            var clock = Stopwatch.StartNew();
            Row result;
            try
            {
                using var connection = db.Open();
                var job = connection.QueryFirst<(string? Title, string? Company, string? Location, string? Description, string? Language, string? SearchRemote)>(
                    "SELECT title AS Title, company AS Company, location AS Location, description AS Description, language AS Language, search_remote AS SearchRemote FROM jobs WHERE id=@id",
                    new { id = sample.job_id });
                var assess = new AssessJob(job.Title ?? "", job.Company ?? "", job.Location ?? "", job.Description ?? "", job.Language ?? "", job.SearchRemote ?? "");
                var decision = await triage.AssessAsync(assess, cfg, TriageService.JobTrack(sample.filter), (prompt, schema, max, thinking, token, accept) =>
                    ai.JsonAsync(prompt, schema, new AiCall(provider, model, key), maxOutputTokens: max, thinkingBudget: thinking, timeoutSeconds: timeoutSeconds, ct: token, accept: accept));
                result = new Row(sample.job_id, sample.group ?? "", sample.should_apply, sample.score, decision.Outcome.ShouldApply, decision.Outcome.MatchScore, clock.Elapsed.TotalSeconds, "");
                if (Environment.GetEnvironmentVariable("ODRADEK_EVAL_OUT") is { Length: > 0 } dump) // a avaliação completa de cada vaga, para ler os motivos
                {
                    Directory.CreateDirectory(dump);
                    File.WriteAllText(Path.Combine(dump, $"vaga-{provider}-{sample.job_id}.json"), new System.Text.Json.Nodes.JsonObject { ["reason"] = decision.Outcome.Reason, ["assessment"] = decision.Outcome.Assessment.DeepClone() }.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                }
            }
            catch (Exception exc)
            {
                result = new Row(sample.job_id, sample.group ?? "", sample.should_apply, sample.score, null, null, clock.Elapsed.TotalSeconds, exc.Message.Replace('\n', ' ').Replace(';', ','));
            }
            finally { gate.Release(); }
            output.WriteLine($"{Interlocked.Increment(ref finished)}/{samples.Count} job {result.JobId} [{result.Group}] gemini={(result.GeminiApply ? "aprova" : "reprova")}/{result.GeminiScore} {provider}={(result.LocalApply is { } a ? (a ? "aprova" : "reprova") : "ERRO")}/{result.LocalScore} {result.Seconds:0}s {result.Error}");
            return result;
        }
        var rows = (await Task.WhenAll(samples.Select(RunAsync))).ToList();

        var answered = rows.Where(r => r.LocalApply is not null).ToList();
        var agree = answered.Count(r => r.LocalApply == r.GeminiApply);
        var missedGood = answered.Count(r => r.GeminiApply && r.LocalApply == false);
        var extraApprovals = answered.Count(r => !r.GeminiApply && r.LocalApply == true);
        var meanDiff = answered.Count == 0 ? 0 : answered.Average(r => Math.Abs((r.LocalScore ?? 0) - r.GeminiScore));
        var meanSeconds = rows.Count == 0 ? 0 : rows.Average(r => r.Seconds);
        var summary = $"provedor={provider} modelo={model} vagas={rows.Count} respondidas={answered.Count} concordância={(answered.Count == 0 ? 0 : 100.0 * agree / answered.Count):0.0}% " +
                      $"boas descartadas={missedGood} aprovações a mais={extraApprovals} diferença média de nota={meanDiff:0.0} média={meanSeconds:0}s/vaga";
        output.WriteLine(summary);
        if (Environment.GetEnvironmentVariable("ODRADEK_EVAL_OUT") is { Length: > 0 } outDir)
        {
            Directory.CreateDirectory(outDir);
            var name = $"avaliacao-{provider}-{model.Replace(':', '_').Replace('/', '_')}";
            var csv = new StringBuilder("job_id;group;gemini_apply;gemini_score;model_apply;model_score;seconds;error\n");
            foreach (var r in rows) csv.AppendLine($"{r.JobId};{r.Group};{r.GeminiApply};{r.GeminiScore};{r.LocalApply};{r.LocalScore};{r.Seconds:0.0};{r.Error}");
            File.WriteAllText(Path.Combine(outDir, name + ".csv"), csv.ToString());
            File.WriteAllText(Path.Combine(outDir, name + ".txt"), summary);
        }
    }

    /// <summary>Roda a medição em sombra de verdade (provedor real, vagas de uma cópia do banco) para conferir o caminho completo; só com <c>ODRADEK_SHADOW_DB</c>.</summary>
    [Fact]
    public async Task Shadow_service_judges_jobs_with_a_real_provider_on_a_copy_of_the_database()
    {
        var dbPath = Environment.GetEnvironmentVariable("ODRADEK_SHADOW_DB");
        if (string.IsNullOrWhiteSpace(dbPath)) return;
        var provider = Environment.GetEnvironmentVariable("ODRADEK_SHADOW_PROVIDER") is { Length: > 0 } p ? p : "codex";
        var steps = int.TryParse(Environment.GetEnvironmentVariable("ODRADEK_SHADOW_STEPS"), out var n) ? n : 3;
        var preset = AiProviders.Preset(provider) ?? throw new InvalidOperationException($"Provedor desconhecido: {provider}");
        var key = preset.Local ? "ollama" : preset.Cli ? "cli" : SecretStore.Get(AiProviders.SecretName(provider));
        var runtime = new AiProviderRuntime(preset with { Enabled = true }, key);
        var db = new Database(dbPath);
        db.Initialize(); // a cópia pode ser de uma versão anterior: cria a tabela ai_shadow
        new SettingsStore(db).SetMany(new Dictionary<string, string> { [ShadowService.ProvidersKey] = provider, [ShadowService.DailyLimitKey] = "500" });
        var ai = new AiClient(AiClient.CreateHttp(), null, null, new AiClientOptions { RetryDelays = [] }, () => [runtime]);
        var shadow = new ShadowService(db, ai, new TriageService(db, ai, _ => ""));
        for (var i = 0; i < steps; i++)
        {
            var judged = await shadow.StepAsync(default);
            output.WriteLine($"passo {i + 1}: {(judged ? "vaga julgada" : "nada a fazer")}");
            if (!judged) break;
        }
        foreach (var stats in ShadowReport.Build(db)) output.WriteLine(ShadowReport.Line(stats));
        using var connection = db.Open();
        foreach (var row in connection.Query<(long JobId, int? Score, int? Apply, int RefScore, int RefApply, double Seconds, string Error)>(
                     "SELECT job_id, match_score, should_apply, reference_score, reference_apply, seconds, error FROM ai_shadow ORDER BY id"))
            output.WriteLine($"job {row.JobId}: {provider}={row.Apply}/{row.Score} referência={row.RefApply}/{row.RefScore} {row.Seconds:0}s {row.Error}");
    }

    /// <summary>Mede, agora, quanto cada provedor leva para uma chamada mínima (o que o Assistente sentiria); só com <c>ODRADEK_LATENCY_PROBE</c>=ids separados por vírgula.</summary>
    [Fact]
    public async Task Providers_latency_probe()
    {
        var ids = Environment.GetEnvironmentVariable("ODRADEK_LATENCY_PROBE");
        if (string.IsNullOrWhiteSpace(ids)) return;
        var models = Environment.GetEnvironmentVariable("ODRADEK_LATENCY_MODELS") is { Length: > 0 } m ? m.Split(',') : null; // id=modelo1;modelo2 não: use um id por vez
        var ai = new AiClient(AiClient.CreateHttp(), null, null, new AiClientOptions { RetryDelays = [] });
        foreach (var id in ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var preset = AiProviders.Preset(id) ?? throw new InvalidOperationException($"Provedor desconhecido: {id}");
            var key = preset.Local ? "ollama" : preset.Cli ? "cli" : SecretStore.Get(AiProviders.SecretName(id));
            var entry = preset with { Enabled = true, Models = models is { Length: > 0 } && ids.Split(',').Length == 1 ? [.. models] : preset.Models };
            var clock = Stopwatch.StartNew();
            var result = await ai.TestAsync(new AiProviderRuntime(entry, key), false);
            output.WriteLine($"{id}: {(result.Ok ? "ok" : "FALHOU")} em {clock.Elapsed.TotalSeconds:0.0}s | {result.Message.Replace('\n', ' ')}");
        }
    }

    /// <summary>Faz uma pergunta de verdade ao Assistente, com os provedores e as chaves do app, sobre uma cópia do banco, e mede o tempo; só com <c>ODRADEK_ASSIST_DB</c>.</summary>
    [Fact]
    public async Task Assistant_answer_time_on_a_copy_of_the_database()
    {
        var dbPath = Environment.GetEnvironmentVariable("ODRADEK_ASSIST_DB");
        if (string.IsNullOrWhiteSpace(dbPath)) return;
        var question = Environment.GetEnvironmentVariable("ODRADEK_ASSIST_QUESTION") is { Length: > 0 } q ? q : "Como você garante a qualidade do código que entrega?";
        var db = new Database(dbPath);
        db.Initialize();
        using var engines = new Odradek.Core.Engines.OdradekEngines(db);
        for (var round = 1; round <= 2; round++)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                var answer = await engines.Assistant.AnswerWithModelAsync(question);
                output.WriteLine($"rodada {round}: {clock.Elapsed.TotalSeconds:0.0}s por {answer.Model} ({answer.Text.Length} caracteres)");
            }
            catch (Exception exc) { output.WriteLine($"rodada {round}: {clock.Elapsed.TotalSeconds:0.0}s ERRO {exc.Message.Replace('\n', ' ')}"); }
        }
    }

    /// <summary>Mostra de quantos caracteres é cada parte do prompt do Assistente (cópia do banco em <c>ODRADEK_ASSIST_DB</c>), sem chamar a IA.</summary>
    [Fact]
    public void Assistant_prompt_size_breakdown()
    {
        var dbPath = Environment.GetEnvironmentVariable("ODRADEK_ASSIST_DB");
        if (string.IsNullOrWhiteSpace(dbPath)) return;
        var db = new Database(dbPath);
        db.Initialize();
        var cfg = new SettingsStore(db).All();
        Dictionary<string, (string Summary, string AnalysisJson)> resumes;
        using (var connection = db.Open())
            resumes = Dapper.SqlMapper.Query<(string Language, string? Summary, string? Json)>(connection, "SELECT language, analysis_summary AS Summary, analysis_json AS Json FROM resumes")
                .ToDictionary(r => r.Language, r => (r.Summary ?? "", r.Json ?? ""));
        foreach (var question in new[] { "Como você garante a qualidade do código que entrega?", "Quantos anos de experiência você tem com C#?", "Qual sua pretensão salarial?" })
        {
            var extra = Odradek.Core.Candidate.SupportDocs.ContextBlock(db, question, Odradek.Core.Candidate.SupportDocs.AssistantBudget);
            var context = Odradek.Core.Engines.Assistant.BuildContext(cfg, lang => resumes.TryGetValue(lang, out var row) ? row : null, extra, mergeResumes: System.Environment.GetEnvironmentVariable("ODRADEK_ASSIST_MERGE") != "0");
            var prompt = Odradek.Core.Engines.Assistant.BuildPrompt(question, context);
            var instructions = prompt.Length - context.Length - question.Length;
            output.WriteLine($"[{question}] total {prompt.Length} | instruções {instructions} | contexto {context.Length} (documentos {extra.Length}) | ~{prompt.Length / 4} tokens");
        }
        foreach (var lang in new[] { "pt", "en" })
            if (resumes.TryGetValue(lang, out var row)) output.WriteLine($"currículo {lang}: resumo {row.Summary.Length}, análise {row.AnalysisJson.Length}");
        foreach (var lang in new[] { "pt", "en" })
            if (resumes.TryGetValue(lang, out var r2) && System.Text.Json.Nodes.JsonNode.Parse(r2.AnalysisJson) is System.Text.Json.Nodes.JsonObject data)
            {
                var dossier = Odradek.Core.Candidate.ResumeAnalysis.ComposeDossier(data, lang);
                output.WriteLine($"dossiê {lang}: {dossier.Length} caracteres (limite {Odradek.Core.Engines.Assistant.ResumeBudget})");
                output.WriteLine(dossier.Substring(0, Math.Min(900, dossier.Length)).Replace('\n', '|'));
            }
        if (resumes.TryGetValue("pt", out var ptRow) && resumes.TryGetValue("en", out var enRow))
        {
            var merge = Odradek.Core.Candidate.DossierMerge.Compose((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(ptRow.AnalysisJson)!, "pt", (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(enRow.AnalysisJson)!, "en");
            output.WriteLine($"MERGE principal {merge.PrimaryLanguage} ({merge.Primary.Length}) + resumo {merge.SecondaryLanguage} ({merge.Addendum.Length})");
            output.WriteLine("ADDENDUM: " + merge.Addendum.Replace('\n', '|'));
        }
        foreach (var key in new[] { "candidate_facts_pt", "candidate_facts_en" }) output.WriteLine($"{key}: {(cfg.TryGetValue(key, out var v) ? v.Length : 0)}");
    }

    /// <summary>Refaz a análise do currículo PT sobre uma cópia do banco e mostra o que muda (nada é gravado no banco); só com <c>ODRADEK_REANALYZE_DB</c>.</summary>
    [Fact]
    public async Task Reanalyze_the_portuguese_resume_on_a_copy()
    {
        var dbPath = Environment.GetEnvironmentVariable("ODRADEK_REANALYZE_DB");
        if (string.IsNullOrWhiteSpace(dbPath)) return;
        var db = new Database(dbPath);
        db.Initialize();
        var cfg = new SettingsStore(db).All();
        var provider = cfg.GetValueOrDefault("ai_provider") is { Length: > 0 } p ? p : "gemini";
        var model = cfg.GetValueOrDefault("ai_model") is { Length: > 0 } m ? m : "gemini-3.5-flash-lite";
        using var engines = new Odradek.Core.Engines.OdradekEngines(db);
        string text, oldProfile;
        using (var connection = db.Open())
        {
            text = Dapper.SqlMapper.ExecuteScalar<string>(connection, "SELECT extracted_text FROM resumes WHERE language='pt'") ?? "";
            oldProfile = Dapper.SqlMapper.ExecuteScalar<string>(connection, "SELECT profile_json FROM resumes WHERE language='pt'") ?? "";
        }
        var ai = engines.Ai;
        var clock = Stopwatch.StartNew();
        var analysis = await Odradek.Core.Candidate.ResumeAnalysis.AnalyzeAsync(text, "pt", provider, model, SecretStore.Get(provider), ai);
        var profile = (System.Text.Json.Nodes.JsonObject)analysis["_profile"]!;
        var before = System.Text.Json.Nodes.JsonNode.Parse(oldProfile)!.AsObject();
        int Count(System.Text.Json.Nodes.JsonObject o, string key) => (o[key] as System.Text.Json.Nodes.JsonArray)?.Count ?? 0;
        int Facts(System.Text.Json.Nodes.JsonObject o) => (o["roles"] as System.Text.Json.Nodes.JsonArray)!.Sum(r => Count(r!.AsObject(), "responsibilities"));
        output.WriteLine($"em {clock.Elapsed.TotalSeconds:0}s | respostas por função antes {Facts(before)} depois {Facts(profile)} | habilidades antes {Count(before, "skills")} depois {Count(profile, "skills")} | cobertura antes {before["coverage"]!["kept"]} depois {profile["coverage"]!["kept"]}");
        var all = profile.ToJsonString();
        foreach (var key in new[] { "300 itens", "dois a três dias", "máquina virtual", "Play Console", "16 KB", "CSRF", "20 unidades" })
            output.WriteLine($"  {key}: {(all.Contains(key, StringComparison.OrdinalIgnoreCase) ? "sim" : "não")}");
        var outPath = Environment.GetEnvironmentVariable("ODRADEK_OUT");
        if (!string.IsNullOrWhiteSpace(outPath)) File.WriteAllText(outPath, profile.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }
}
