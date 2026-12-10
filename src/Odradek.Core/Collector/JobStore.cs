using System.Text.RegularExpressions;
using Dapper;
using Odradek.Core.Data;

namespace Odradek.Core.Collector;

/// <summary>Gravação de vagas coletadas, compartilhada pelo ciclo de coleta e pela importação do LinkedIn.</summary>
public static partial class JobStore
{
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex Tags();

    /// <summary>Quantos dias para trás uma vaga igual conta como a mesma (repostagem, outro site, outro ID do LinkedIn).</summary>
    public const int SameJobDays = 90;
    /// <summary>Quanto do texto da vaga menor precisa estar na outra para ser a mesma vaga (trechos de 3 palavras).</summary>
    public const double SameTextShare = 0.85;
    private const int MinWords = 30;

    /// <summary>
    /// Grava a vaga; devolve o id, ou <c>null</c> se ela já existia: o mesmo fingerprint (URL, empresa, título, local) ou a mesma vaga
    /// repostada, vista em outro site ou com outro ID (mesma empresa e título, texto praticamente igual; ver <see cref="SameAs"/>).
    /// A repetida não é gravada, então não passa de novo pela triagem da IA nem entra na fila de candidatura; a URL dela fica em
    /// <c>job_aliases</c>, para as importações não lerem a página de novo.
    /// </summary>
    public static long? Insert(Database db, CollectedJob job)
    {
        using var connection = db.Open();
        var key = SameKey(job.Company, job.Title);
        if (SameAs(connection, key, job.Location, job.Description) is { } original)
        {
            connection.Execute("""
                INSERT INTO job_aliases(url, source, source_id, job_id, seen_at) VALUES(@Url, @Source, @SourceId, @original, @now)
                ON CONFLICT(url) DO UPDATE SET seen_at=excluded.seen_at
                """, new { job.Url, job.Source, SourceId = job.SourceId ?? "", original, now = Clock.NowIso() });
            return null;
        }
        var (language, confidence) = LanguageDetector.Detect(job.Title + "\n" + Tags().Replace(job.Description, " "));
        return connection.ExecuteScalar<long?>("""
            INSERT INTO jobs(source,source_id,title,company,location,description,url,posted_at,first_seen_at,fingerprint,language,language_confidence,search_filter_id,search_remote,same_key)
            VALUES(@Source,@SourceId,@Title,@Company,@Location,@Description,@Url,@PostedAt,@Now,@Fingerprint,@Language,@Confidence,@FilterId,@SearchRemote,@Key)
            ON CONFLICT(fingerprint) DO NOTHING RETURNING id
            """, new
        {
            job.Source, job.SourceId, job.Title, job.Company, job.Location, job.Description, job.Url, job.PostedAt, Now = Clock.NowIso(),
            Fingerprint = Odradek.Core.Fingerprint.Of(job.Url, job.Company, job.Title, job.Location), Language = language, Confidence = confidence,
            job.FilterId, job.SearchRemote, Key = key,
        });
    }

    /// <summary>Empresa e título sem acento, caixa e pontuação ("Lemon.io" = "lemon io"); vazio quando falta um dos dois.</summary>
    public static string SameKey(string? company, string? title)
    {
        var c = Text.NormalizeText(company);
        var t = Text.NormalizeText(title);
        return c.Length == 0 || t.Length == 0 ? "" : c + "|" + t;
    }

    /// <summary>O id da vaga já gravada que é esta mesma, ou null.</summary>
    private static long? SameAs(Microsoft.Data.Sqlite.SqliteConnection connection, string key, string location, string description)
    {
        if (key.Length == 0) return null;
        var since = Clock.ToIso(DateTime.UtcNow.AddDays(-SameJobDays));
        var candidates = connection.Query<(long Id, string Location, string Description)>(
            "SELECT id, location, description FROM jobs WHERE same_key=@key AND first_seen_at>=@since ORDER BY id DESC LIMIT 20", new { key, since });
        foreach (var (id, otherLocation, otherDescription) in candidates)
            if (SameText(description, otherDescription, location, otherLocation)) return id;
        return null;
    }

    /// <summary>
    /// Mesmo texto: pelo menos <see cref="SameTextShare"/> dos trechos de 3 palavras da descrição menor estão na outra (o HTML de cada
    /// site muda, o texto não). Com pouco texto (menos de 30 palavras em uma delas), só conta como a mesma com o texto igual e no mesmo local.
    /// </summary>
    public static bool SameText(string? description, string? other, string? location = "", string? otherLocation = "")
    {
        var a = Words(description);
        var b = Words(other);
        if (a.Length < MinWords || b.Length < MinWords)
            return a.SequenceEqual(b) && Text.NormalizeText(location) == Text.NormalizeText(otherLocation);
        var sa = Shingles(a);
        var sb = Shingles(b);
        var (small, large) = sa.Count <= sb.Count ? (sa, sb) : (sb, sa);
        return small.Count(large.Contains) >= SameTextShare * small.Count;
    }

    private static string[] Words(string? html) =>
        Text.NormalizeText(System.Net.WebUtility.HtmlDecode(Tags().Replace(html ?? "", " "))).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static HashSet<string> Shingles(string[] words)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 2 < words.Length; i++) set.Add(words[i] + " " + words[i + 1] + " " + words[i + 2]);
        return set;
    }
}
