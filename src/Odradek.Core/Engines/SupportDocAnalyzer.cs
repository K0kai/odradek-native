using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Candidate;
using Odradek.Core.Data;
using Odradek.Core.Queue;

namespace Odradek.Core.Engines;

/// <summary>Análise de um documento de apoio já guardado (item <c>support_doc_analysis</c> da fila).</summary>
public sealed class SupportDocAnalyzer(Database db, AiClient ai, Func<string, string>? secret = null)
{
    private readonly Func<string, string> _secret = secret ?? (name => SecretStore.Get(name));

    private sealed class Row
    {
        public string Title { get; set; } = "";
        public string ExtractedText { get; set; } = "";
    }

    private Row? Get(long id)
    {
        using var connection = db.Open();
        return connection.QueryFirstOrDefault<Row>("SELECT title, extracted_text FROM support_docs WHERE id=@id", new { id });
    }

    public async Task<string> RunAsync(long id, string provider, string model, string apiKey, string nowIso,
        ResumeAnalysis.ProfileCall? call = null, DateOnly? today = null, CancellationToken ct = default)
    {
        var row = Get(id);
        if (row is null) return $"Documento de apoio #{id} foi removido; nada a analisar.";
        var resumeRoles = ResumeData.MergedProfile(db, resumesOnly: true)?.Profile;
        var profile = await SupportDocAnalysis.AnalyzeAsync(row.Title, row.ExtractedText, resumeRoles, id, provider, model, apiKey, ai, call, today, ct);
        var message = $"Documento “{row.Title}”: análise da IA concluída ({provider}/{model}).";
        using (var connection = db.Open())
            connection.Execute(
                @"UPDATE support_docs SET profile_json=@profile, digest=@digest, status='ok', error='', message=@message, provider=@provider, model=@model, analyzed_at=@now
                  WHERE id=@id",
                new { profile = profile.ToJsonString(Json.Options), digest = SupportDocAnalysis.Digest(profile), message, provider, model, now = nowIso, id });
        db.Bus.Publish(new ResumesChanged());
        return message;
    }

    public void MarkError(long id, string error)
    {
        using (var connection = db.Open())
            connection.Execute("UPDATE support_docs SET status='error', error=@error, message=@message WHERE id=@id",
                new { error = Text.Take(error, 1000), message = Text.Take($"Falha na análise — {error}", 500), id });
        db.Bus.Publish(new ResumesChanged());
    }

    /// <summary>Handler do tipo <c>support_doc_analysis</c> da fila.</summary>
    public QueueHandler Handler => async (job, ct) =>
    {
        var id = long.TryParse(Text.PyStr(job.Payload["doc_id"]), out var parsed) ? parsed : 0;
        var cfg = new SettingsStore(db).All();
        var provider = (cfg.GetValueOrDefault("ai_provider") ?? "gemini").ToLowerInvariant();
        var model = (cfg.GetValueOrDefault("ai_model") ?? "gemini-3.5-flash-lite").Trim();
        try
        {
            return await RunAsync(id, provider, model, _secret(provider), Clock.NowIso(), ct: ct);
        }
        catch (AiUnavailableException)
        {
            throw; // a fila repete com backoff; o documento continua "pending"
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MarkError(id, $"{ex.GetType().Name.Replace("Exception", "Error")}: {ex.Message}");
            throw;
        }
    };
}
