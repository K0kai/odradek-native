using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Ai;
using Odradek.Core.Candidate;
using Odradek.Core.Data;

namespace Odradek.Core.Engines;

/// <summary>Currículo para a vaga, só a pedido do usuário. Não troca o currículo anexado nas candidaturas nem muda o status da vaga.</summary>
public sealed partial class TriageService
{
    public sealed record SavedResume(string Body, IReadOnlyList<string> Notes);

    public SavedResume? LoadTailoredResume(long jobId)
    {
        using var connection = db.Open();
        var row = connection.QueryFirstOrDefault<(string Body, string Notes)?>("SELECT body, notes FROM tailored_resumes WHERE job_id=@jobId", new { jobId });
        return row is { } r ? new SavedResume(r.Body, JsonSerializer.Deserialize<string[]>(r.Notes) ?? []) : null;
    }

    /// <summary>Grava o texto editado na prévia.</summary>
    public void SaveTailoredResume(long jobId, string body)
    {
        using var connection = db.Open();
        connection.Execute("UPDATE tailored_resumes SET body=@body, updated_at=@stamp WHERE job_id=@jobId", new { jobId, body, stamp = Clock.NowIso() });
    }

    /// <summary>Gera e grava (substitui o anterior).</summary>
    public async Task<SavedResume> CreateTailoredResumeAsync(long jobId, CallJson? callJson = null, CancellationToken ct = default)
    {
        var cfg = new SettingsStore(db).All();
        JobRow? job;
        string sourceText;
        using (var connection = db.Open())
        {
            job = connection.QueryFirstOrDefault<JobRow>($"SELECT {JobColumns} FROM jobs WHERE id=@jobId", new { jobId });
            sourceText = string.Join('\n', connection.Query<string>("SELECT COALESCE(extracted_text,'') FROM resumes"));
        }
        if (job is null) throw new TriageValidationException("Vaga não encontrada.");
        var language = job.Language ?? "";
        if (language is not ("pt" or "en")) throw new TriageValidationException("Idioma da vaga incerto. Corrija o idioma antes de gerar o currículo.");
        if (string.IsNullOrWhiteSpace(job.Description)) throw new TriageValidationException("Vaga sem descrição: não há o que usar para montar o currículo.");
        var bundle = ResumeData.MergedProfile(db, language)
            ?? throw new TriageValidationException("Faça upload e análise de um currículo antes.");
        var profile = DeclaredFacts.AddTo(bundle.Profile, cfg);

        var (provider, model) = ProviderAndModel(cfg);
        var used = model;
        if (callJson is null)
        {
            var apiKey = _secret(provider);
            if (apiKey.Length == 0) throw new AiUnavailableException("Configure a chave da API de IA para gerar o currículo.");
            var aiCall = new AiCall(provider, model, apiKey);
            callJson = (prompt, schema, max, thinking, token, accept) =>
                ai.JsonAsync(prompt, schema, aiCall, maxOutputTokens: max, thinkingBudget: thinking, onModel: m => used = m, ct: token, accept: accept);
        }
        var request = TailoredResume.Prompt(profile, language, job.Title ?? "", job.Company ?? "", job.Description);
        // Resposta resumida demais passa a vez ao próximo modelo; se nenhum fizer melhor, ela ainda vale mais que um erro.
        JsonObject? thin = null;
        JsonObject reply;
        try
        {
            reply = await callJson(request, TailoredResume.Schema(), 8192, null, ct, answer =>
            {
                var reason = TailoredResume.Thin(profile, answer);
                if (reason is not null && answer["roles"] is JsonArray { Count: > 0 }) thin = (JsonObject)answer.DeepClone();
                return reason;
            });
        }
        catch (Exception) when (thin is not null && !ct.IsCancellationRequested)
        {
            reply = thin;
        }
        var document = TailoredResume.Build(profile, reply, cfg, language, sourceText, $"{job.Title} {Text.StripTags(job.Description)}", job.Title ?? "");

        var (finalProvider, finalModel) = AiClient.SplitModelLabel(provider, used);
        var stamp = Clock.NowIso();
        using (var connection = db.Open())
            connection.Execute(
                @"INSERT INTO tailored_resumes(job_id,language,provider,model,body,notes,created_at,updated_at)
                  VALUES(@jobId,@language,@finalProvider,@finalModel,@body,@notes,@stamp,@stamp)
                  ON CONFLICT(job_id) DO UPDATE SET language=excluded.language,provider=excluded.provider,model=excluded.model,body=excluded.body,
                    notes=excluded.notes,updated_at=excluded.updated_at",
                new { jobId, language, finalProvider, finalModel, body = document.Body, notes = JsonSerializer.Serialize(document.Notes), stamp });
        return new SavedResume(document.Body, document.Notes);
    }
}
