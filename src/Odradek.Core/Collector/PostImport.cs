using System.Security.Cryptography;
using System.Text;
using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Data;

namespace Odradek.Core.Collector;

/// <summary>Os campos de um anúncio colado, já conferidos pelo usuário.</summary>
public sealed record PostDraft(string Title, string Company, string Location, string Language);

/// <summary>
/// Vaga anunciada em texto solto (post do LinkedIn, mensagem de grupo) que o usuário cola no app. Entra direto em "Vale a pena olhar",
/// sem triagem: quem escolheu foi o usuário. O texto fica inteiro na descrição, de onde saem os e-mails que o envio aceita.
/// </summary>
public static class PostImport
{
    public const string Source = "Post";
    private const string Scheme = "post:";

    /// <summary>A vaga não tem página: não há o que abrir no navegador nem onde a candidatura automática preencher.</summary>
    public static bool IsPostUrl(string? url) => (url ?? "").StartsWith(Scheme, StringComparison.Ordinal);

    /// <summary>Endereço interno, estável para o mesmo texto: distingue posts entre si e reconhece o mesmo colado de novo.</summary>
    private static string UrlFor(string text) =>
        Scheme + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text.NormalizeText(text + " " + string.Join(' ', Emails.Extract(text))))));

    /// <summary>Grava o post. Se ele (ou a mesma vaga) já existia, devolve a existente sem mudar nada nela.</summary>
    public static (long Id, bool Existing) Save(Database db, string text, PostDraft draft)
    {
        var description = (text ?? "").Trim();
        var title = draft.Title.Trim();
        if (description.Length == 0) throw new ActionException("Cole o texto do anúncio.");
        if (description.Length > LinkedInImport.MaxDescription) throw new ActionException("Texto longo demais para um anúncio.");
        if (title.Length == 0) throw new ActionException("Informe o título da vaga.");
        if (draft.Language is not ("pt" or "en")) throw new ActionException("Escolha o idioma da vaga.");
        var url = UrlFor(description);
        var job = new CollectedJob(Source, url[Scheme.Length..], Text.Take(title, 300), Text.Take(draft.Company.Trim(), 200), Text.Take(draft.Location.Trim(), 200), description, url, null);
        if (Find(db, url) is { } known) return (known, true);
        if (JobStore.Insert(db, job) is not { } id)
            return (Find(db, url) ?? throw new ActionException("Esta vaga já existe no banco."), true);
        using (var connection = db.Open())
            connection.Execute("UPDATE jobs SET status='worth', language=@language, language_confidence=1, notes='Importada de um post.' WHERE id=@id",
                new { id, language = draft.Language });
        db.Bus.Publish(new JobsChanged([id]));
        new EventLogStore(db).Add("success", "collector", $"Vaga #{id} importada de um post.");
        return (id, false);
    }

    private static long? Find(Database db, string url)
    {
        using var connection = db.Open();
        return connection.ExecuteScalar<long?>("SELECT id FROM jobs WHERE url=@url UNION ALL SELECT job_id FROM job_aliases WHERE url=@url LIMIT 1", new { url });
    }
}
