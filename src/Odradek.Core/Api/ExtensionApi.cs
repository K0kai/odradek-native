using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Collector;
using Odradek.Core.Data;
using Odradek.Core.Engines;

namespace Odradek.Core.Api;

/// <summary>Rotas que a extensão do navegador chama com o token de pareamento (<c>web/extension_token.py:EXTENSION_PATHS</c>).</summary>
public sealed class ExtensionApi(Database db, Func<Assistant> assistant, Func<HttpClient>? http = null, LinkedInQueue? queue = null, IndeedQueue? indeedQueue = null)
{
    public static readonly IReadOnlyList<string> Paths =
    [
        "/api/assistant", "/api/autofill-resume", "/api/linkedin-import", "/api/indeed-import",
        "/api/auto-apply/cookie-requests", "/api/auto-apply/cookies", "/api/autofill-profile",
    ];

    public const int MaxProfileChars = 200_000;

    /// <summary>Domínios cujos cookies a candidatura automática pediu (a extensão consulta a cada 30 s).</summary>
    public static ApiResult CookieRequests() =>
        ApiResult.Ok(new JsonObject { ["domains"] = new JsonArray(Apply.ApplyRuntime.PendingDomains().Select(d => (JsonNode?)d).ToArray()) });

    /// <summary>
    /// Cookies de um domínio pedido, lidos pela extensão no navegador do usuário (<c>{"domain", "cookies": [chrome.cookies.Cookie]}</c>).
    /// Domínio que não foi pedido é recusado; nada é gravado em disco nem no log (fica só no perfil do navegador da candidatura).
    /// </summary>
    public static ApiResult DeliverCookies(JsonObject body)
    {
        var domain = Text.PyStr(body["domain"]).Trim().ToLowerInvariant();
        if (domain.Length == 0 || body["cookies"] is not JsonArray list) return ApiResult.Error("Corpo inválido");
        var cookies = list.OfType<JsonObject>().Take(400).Select(c => new Apply.BrowserCookie(
            Text.PyStr(c["name"]), Text.PyStrRaw(c["value"] ?? JsonValue.Create("")), Text.PyStr(c["domain"]), Text.PyStr(c["path"]) is { Length: > 0 } p ? p : "/",
            c["expirationDate"] is JsonValue e && e.TryGetValue<double>(out var exp) ? exp : null,
            c["secure"] is JsonValue s && s.TryGetValue<bool>(out var secure) && secure,
            c["httpOnly"] is JsonValue h && h.TryGetValue<bool>(out var httpOnly) && httpOnly,
            Text.PyStr(c["sameSite"]))).Where(c => c.Name.Length > 0).ToList();
        var accepted = Apply.ApplyRuntime.Deliver(domain, cookies);
        return ApiResult.Ok(new JsonObject { ["ok"] = accepted, ["requested"] = accepted });
    }

    /// <summary>Perfil da extensão (<c>{profile, educations, fields, whitelist, phoneFormats}</c>) para a candidatura automática usar o mesmo preenchimento.</summary>
    public ApiResult SaveProfile(JsonObject body)
    {
        var saved = new JsonObject();
        foreach (var key in new[] { "profile", "educations", "fields", "whitelist", "phoneFormats" })
            if (body[key] is { } node) saved[key] = node.DeepClone();
        if (saved["profile"] is not JsonObject) return ApiResult.Error("Perfil ausente");
        var json = saved.ToJsonString();
        if (json.Length > MaxProfileChars) return ApiResult.Error("Perfil grande demais");
        new SettingsStore(db).Set(Apply.ApplyProfile.SettingKey, json);
        return ApiResult.Ok(new JsonObject { ["ok"] = true });
    }

    /// <summary>Vagas do Indeed lidas pela extensão na aba do usuário (já com descrição). Ver <see cref="IndeedImport.Handle"/>.</summary>
    public ApiResult ImportIndeed(JsonObject body) => IndeedImport.Handle(db, body, indeedQueue);

    /// <summary>
    /// Recebe da extensão as vagas da página do LinkedIn do usuário (ex.: "Recomendadas para você"), busca os detalhes no endpoint público
    /// e as grava como vagas novas. Corpo: <c>{"jobs":[{"id","title","company","location"}]}</c>.
    /// </summary>
    public Task<ApiResult> ImportLinkedInAsync(JsonObject body, CancellationToken ct = default) => LinkedInImport.HandleAsync(db, body, http, ct, queue);

    public ApiResult AutofillResume(string language)
    {
        using var connection = db.Open();
        if (connection.ExecuteScalar<long?>("SELECT id FROM resumes WHERE language=@language", new { language }) is null)
            return ApiResult.Error("Currículo não cadastrado neste idioma.", 404);
        return ResumeActions.ReadPdf(connection, language) is { } pdf ? ApiResult.Pdf(pdf) : ApiResult.Error("Arquivo de currículo indisponível.", 404);
    }

    /// <summary>Responde a pergunta de um formulário. Validação e IA indisponível seguem os códigos do Python (400 e 503).</summary>
    public async Task<ApiResult> AssistantAsync(string? message, string? history, CancellationToken ct = default)
    {
        try
        {
            var answer = await assistant().AnswerWithModelAsync((message ?? "").Trim(), JsonValue.Create(string.IsNullOrEmpty(history) ? "[]" : history), ct).ConfigureAwait(false);
            return ApiResult.Ok(new JsonObject { ["ok"] = true, ["answer"] = answer.Text, ["model"] = answer.Model });
        }
        catch (AiUnavailableException ex) { return ApiResult.Error(ex.Message, 503); }
        catch (ActionException ex) { return ApiResult.Error(ex.Message); }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return ApiResult.Error("Falha ao gerar resposta.", 500);
        }
    }
}
