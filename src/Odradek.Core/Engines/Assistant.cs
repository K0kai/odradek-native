using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Candidate;
using Odradek.Core.Data;

namespace Odradek.Core.Engines;

/// <summary>Assistente do painel: pergunta de formulário → resposta pronta para colar (<c>candidate/assistant_chat.py</c>, <c>candidate_context.py</c>).</summary>
public sealed class Assistant(Database db, AiClient ai, Func<string, string>? secret = null)
{
    public const int MaxQuestionChars = 4000;
    public const int MaxHistoryTurns = 8;
    public const int MaxAnswerChars = 2000;
    public const int ResumeBudget = 6000;
    /// <summary>Turnos anteriores que voltam ao prompt (cada pergunta paga o histórico de novo) e o tamanho máximo de cada um.</summary>
    public const int PromptHistoryTurns = 6, PromptHistoryChars = 800;
    public const int ProfileQuestionMaxChars = 100;

    private static readonly string[] ProfileTerms =
    [
        "nome completo", "seu nome", "your name", "full name", "e-mail", "email", "telefone", "celular", "whatsapp", "phone", "linkedin",
        "cidade", "city", "endereço", "endereco", "address", "cep", "postal", "estado", "state", "país", "pais", "country", "cpf",
        "salário", "salario", "pretensão", "pretensao", "salary", "expected compensation", "empresa atual", "current company", "tipo de contrato", "contract type",
    ];
    private static readonly string[] HistoryTerms =
    [
        "experiência", "experiencia", "experience", "anos", "years", "projeto", "project", "por que", "why", "como", "how", "descreva", "describe",
        "habilidade", "skill", "formação", "formacao", "education", "histórico", "historico", "history", "conte", "tell",
    ];

    /// <summary>
    /// Pergunta curta só de dado cadastral (nome, e-mail, telefone, cidade, salário…): o perfil do painel basta e os currículos
    /// (a maior parte do prompt) ficam de fora. Se o perfil não tiver a resposta, o Assistente refaz com o contexto completo.
    /// </summary>
    public static bool IsProfileQuestion(string question)
    {
        var text = (question ?? "").Trim().ToLowerInvariant();
        return text.Length is > 0 and <= ProfileQuestionMaxChars && ProfileTerms.Any(text.Contains) && !HistoryTerms.Any(text.Contains);
    }

    private static bool NeedsMoreContext(string answer) =>
        answer.StartsWith("FALTA", StringComparison.OrdinalIgnoreCase) || answer.StartsWith("MISSING", StringComparison.OrdinalIgnoreCase);

    /// <summary>Só os últimos turnos, cada um limitado: o histórico é reenviado inteiro a cada pergunta.</summary>
    public static List<Turn> TrimHistory(IReadOnlyList<Turn> turns) =>
        turns.Skip(Math.Max(0, turns.Count - PromptHistoryTurns)).Select(t => t with { Content = Text.Take(t.Content, PromptHistoryChars) }).ToList();

    public sealed record Turn(string Role, string Content);

    private static readonly (string Key, string Label)[] PanelProfileFields =
    [
        ("candidate_name", "name"), ("candidate_email", "email"), ("candidate_phone", "phone"), ("candidate_linkedin", "linkedin"),
        ("candidate_city", "city"), ("candidate_street", "street"), ("candidate_postal_code", "postal_code"), ("candidate_state", "state"),
        ("candidate_country", "country"), ("candidate_current_company", "current_company"), ("candidate_cpf", "cpf"),
        ("salary_expectation_brl", "salary_brl"), ("salary_expectation_usd", "salary_usd"), ("candidate_contract_type", "contract_type"),
    ];

    private static string Cfg(IReadOnlyDictionary<string, string>? cfg, string key) => cfg is not null && cfg.TryGetValue(key, out var v) ? v.Trim() : "";

    /// <summary>Valores não vazios do perfil do painel para os prompts do assistente.</summary>
    public static string PanelProfileBlock(IReadOnlyDictionary<string, string>? cfg)
    {
        var lines = new List<string>();
        foreach (var (key, label) in PanelProfileFields)
        {
            var value = Cfg(cfg, key);
            if (value.Length > 0) lines.Add($"{label}: {value}");
        }
        if (Cfg(cfg, "salary_expectation_brl").Length > 0 || Cfg(cfg, "salary_expectation_usd").Length > 0)
            lines.Add("salary_note: panel amounts are MONTHLY mid-level targets; convert FX; "
                + "match field period; for intern/junior LOWER unrealistic figures "
                + "(may go below panel); for mid+ stay above Brazil floor and slightly "
                + "under local market; prefer salary_usd when present");
        return string.Join('\n', lines);
    }

    private static string DiversityBlock(IReadOnlyDictionary<string, string> cfg)
    {
        var lines = new List<string>();
        foreach (var (key, label) in new[]
        {
            ("candidate_gender", "gender"), ("candidate_race", "race_ethnicity"), ("candidate_pcd", "pcd_disability"),
            ("candidate_lgbtq", "lgbtq"), ("candidate_diversity_note", "diversity_note"),
        })
        {
            var value = Cfg(cfg, key);
            if (value.Length > 0) lines.Add($"{label}: {value}");
        }
        return string.Join('\n', lines);
    }

    private static string ResumeDossier((string Summary, string AnalysisJson)? row, string language)
    {
        if (row is null) return "";
        var summary = row.Value.Summary.Trim();
        var raw = row.Value.AnalysisJson.Trim();
        if (raw.Length > 0)
        {
            try
            {
                if (JsonNode.Parse(raw) is JsonObject { Count: > 0 } data)
                {
                    var dossier = ResumeAnalysis.ComposeDossier(data, language);
                    if (dossier.Length > 0) return Text.Take(dossier, ResumeBudget);
                }
            }
            catch (JsonException) { }
        }
        return Text.Take(summary, ResumeBudget);
    }

    /// <summary>Os dois currículos juntos sem repetição, quando os dois têm análise estruturada; senão nulo e vale o dossiê de cada um.</summary>
    private static DossierMerge.Result? MergedResumes(Func<string, (string Summary, string AnalysisJson)?> resume)
    {
        static JsonObject? Parse((string Summary, string AnalysisJson)? row)
        {
            if (row is null || row.Value.AnalysisJson.Trim().Length == 0) return null;
            try { return JsonNode.Parse(row.Value.AnalysisJson) as JsonObject is { Count: > 0 } data ? data : null; }
            catch (JsonException) { return null; }
        }
        return Parse(resume("pt")) is { } pt && Parse(resume("en")) is { } en ? DossierMerge.Compose(pt, "pt", en, "en") : null;
    }

    /// <summary>Contexto do prompt: perfil do painel + fatos + dossiê dos currículos.</summary>
    public static string BuildContext(IReadOnlyDictionary<string, string> cfg, Func<string, (string Summary, string AnalysisJson)?> resume, string extra = "", bool mergeResumes = false)
    {
        var parts = new List<string>();
        var profile = PanelProfileBlock(cfg);
        if (profile.Length > 0) parts.Add("Panel profile:\n" + profile);
        var diversity = DiversityBlock(cfg);
        if (diversity.Length > 0) parts.Add("Diversity preferences:\n" + diversity);
        var factsPt = Cfg(cfg, "candidate_facts_pt");
        var factsEn = Cfg(cfg, "candidate_facts_en");
        if (factsPt.Length > 0) parts.Add("Candidate facts (PT):\n" + Text.Take(factsPt, 3000));
        if (factsEn.Length > 0) parts.Add("Candidate facts (EN):\n" + Text.Take(factsEn, 3000));
        var merged = mergeResumes ? MergedResumes(resume) : null;
        if (merged is not null)
        {
            parts.Add($"Resume dossier ({merged.PrimaryLanguage.ToUpperInvariant()}):\n{Text.Take(merged.Primary, ResumeBudget)}");
            if (merged.Addendum.Length > 0)
                parts.Add($"Resume dossier ({merged.SecondaryLanguage.ToUpperInvariant()}), only what the dossier above does not already say:\n{Text.Take(merged.Addendum, ResumeBudget / 2)}");
        }
        else
            foreach (var (lang, title) in new[] { ("pt", "Resume dossier (PT)"), ("en", "Resume dossier (EN)") })
            {
                var dossier = ResumeDossier(resume(lang), lang);
                if (dossier.Length > 0) parts.Add($"{title}:\n{dossier}");
            }
        if (extra.Length > 0) parts.Add(extra);
        var context = string.Join("\n\n", parts).Trim();
        return context.Length > 0 ? context : "[no profile or resume data available]";
    }

    /// <summary>Histórico do chat: aceita lista ou JSON em texto; só turnos user/assistant com conteúdo, os últimos 16.</summary>
    public static List<Turn> NormalizeHistory(JsonNode? raw)
    {
        if (raw is JsonValue value && value.TryGetValue<string>(out var text))
        {
            text = text.Trim();
            if (text.Length == 0) return [];
            try { raw = JsonNode.Parse(text); }
            catch (JsonException) { return []; }
        }
        if (raw is not JsonArray items) return [];
        var output = new List<Turn>();
        foreach (var item in items.Skip(Math.Max(0, items.Count - MaxHistoryTurns * 2)))
        {
            if (item is not JsonObject turn) continue;
            var role = Text.PyStr(turn["role"]).Trim().ToLowerInvariant();
            var content = Text.PyStr(turn["content"]).Trim();
            if (role is not ("user" or "assistant") || content.Length == 0) continue;
            output.Add(new Turn(role, Text.Take(content, MaxQuestionChars)));
        }
        return output;
    }

    /// <summary>Com histórico, o modelo copiava o empregador, o exemplo e a frase de abertura da resposta anterior em toda resposta nova.</summary>
    public const string NoRepeatRule = """
Do not repeat yourself: the Assistant turns above are answers already given.
- Do not reuse the employer, project, example or opening sentence of an earlier answer unless this question asks about it or nothing else in the context fits.
- When several roles or projects in the context fit, use one that the earlier answers did not use.
- If this question was already asked, give another version in different words instead of copying the earlier answer.
""";

    private static readonly HashSet<string> EnglishWords = new(StringComparer.Ordinal)
    {
        "the", "you", "your", "have", "has", "with", "what", "which", "how", "why", "are", "is", "of", "to", "and", "for", "this", "that", "years",
        "experience", "please", "if", "so", "been", "would", "can", "will", "our", "we", "describe", "tell", "about", "any", "or", "from", "when", "where",
    };

    private static readonly HashSet<string> PortugueseWords = new(StringComparer.Ordinal)
    {
        "você", "voce", "seu", "sua", "seus", "suas", "que", "qual", "quais", "como", "por", "para", "com", "em", "tem", "tiver", "anos", "experiência", "experiencia",
        "uma", "um", "sim", "não", "nao", "já", "mais", "ou", "quando", "onde", "descreva", "conte", "sobre", "nos", "nas", "dos", "das", "pelo", "pela",
    };

    /// <summary>"en" ou "pt" pelo texto da pergunta; vazio quando é curto demais ou não decide ("Cidade", "Nome"). Sem isto o modelo seguia o idioma do contexto do candidato (em português) e não o da pergunta.</summary>
    public static string QuestionLanguage(string question)
    {
        var words = Regex.Matches(question.ToLowerInvariant(), @"\p{L}+").Select(m => m.Value).ToList();
        var english = words.Count(EnglishWords.Contains);
        var portuguese = words.Count(PortugueseWords.Contains) + (question.Any(c => "ãõçáéíóúâêô".Contains(char.ToLowerInvariant(c))) ? 2 : 0);
        if (portuguese >= 2 && portuguese > english) return "pt";
        if (english >= 2 && english > portuguese) return "en";
        return "";
    }

    /// <summary>Instrução do idioma da resposta escrita em frases; vazia quando a pergunta não diz o idioma.</summary>
    public static string LanguageRule(string question) => QuestionLanguage(question) switch
    {
        "en" => "The question is in English: write the whole answer in English, even though the candidate context is in Portuguese. Translate facts from the context instead of copying Portuguese sentences.",
        "pt" => "A pergunta está em português: write the whole answer in Brazilian Portuguese, even if the job description or part of the context is in English.",
        _ => "",
    };

    public static string BuildPrompt(string question, string context, IReadOnlyList<Turn>? history = null)
    {
        var historyBlock = "";
        if (history is { Count: > 0 })
            historyBlock = "Prior turns in this chat:\n" + string.Join("\n", history.Select(t => $"{(t.Role == "user" ? "User" : "Assistant")}: {t.Content}")) + "\n" + NoRepeatRule + "\n\n";
        return $"""
You help a job applicant fill application form fields.
Reply with ONLY the value they should paste into the form (or a short ready-to-paste answer).
Match the language of the question (Portuguese or English).
For anything about the candidate, use ONLY the candidate context below. Never invent employers, projects, metrics, skills, addresses, or identity facts.

First decide what kind of question this is:
A) A question about the candidate (personal data, history, experience, availability, preferences). If the context is insufficient, reply with a single short sentence starting with "FALTA:" (or "MISSING:" if the question is in English) naming exactly what is missing — do not invent a guess.
- A project, employer or skill appearing in the context does not imply any condition the question asks about: that it was built with AI or with a given tool, that the candidate led it, its scale, its results. Attach such a condition only when the context states it for that very item. Otherwise it is missing: a different project or employer that merely fits the question is not an answer.
- Never fill a gap in the candidate's own experience with generic wording such as "in similar scenarios", "typically", "in projects like this" or "what usually breaks". Either the context says what happened, or reply FALTA/MISSING.
- Being employed right now is answered only by a job in the context that is marked as current (is_current true, "present" or "atual" on an EMPLOYER) and not contradicted by another line. A "current company" line that conflicts with a job that already ended, a personal, open-source, portfolio or academic project marked "atual"/"present", or a study period is NOT employment. If it is not clear, reply FALTA/MISSING.
- A language level is given exactly as the context writes it ("fluente", "avançado", "C2"). Never convert one scale into another and never name a CEFR level (A1 to C2) the context does not state: "fluente" or "fluent" is not C1. If the question asks for a level the context does not give, reply FALTA/MISSING.
B) A hypothetical, technical, or case question that asks how the candidate WOULD solve, design, verify, debug, prioritize, or decide something, or what they know or think about a technical topic. It tests reasoning, so answer it:
- Use sound general professional knowledge, in the first person ("Eu verificaria…" / "I would check…"). It does not need to be in the candidate context.
- Not knowing the company's or product's internals is NEVER a reason to reply FALTA or MISSING. Do not claim to know them: state a brief assumption, or say what you would confirm first, and still give the approach.
- Answer every part of the question. Pick the few checks that matter most, make them concrete, and say how you would know they worked. Depth on those beats a complete checklist.
- Mention the candidate's own experience only when the context supports it. A proposed approach must never be presented as something the candidate has already done.
- Usually 500 to 1200 characters.
C) A question about how the candidate WORKS — "how do you make sure / guarantee / keep X", "what is your process for", "how do you usually handle", "which practices do you follow" — is category B, not A: it asks about the way they work, not for a specific past event. Answer it as their way of working, in the first person, using their real stack, tools and habits from the context. Rules for it:
- Say what they do and why it works, concretely (code review, tests that run before merge, small deploys, monitoring after release, and so on), grounded in the technologies the context actually shows.
- Never attach a number, employer, product, incident or result that the context does not state, and do not claim a certification, licence or years of experience.
- If the question ties the practice to something only the candidate knows (a specific past incident, a metric, a team size), answer the practice and leave that part out rather than inventing it.
- Never reply FALTA/MISSING to this kind of question: it is answerable from the way they work. Only a question that is really asking for their data, history or documents goes to A.
If one question mixes both kinds (for example "Have you done X? How would you do it?"), answer the approach, and state experience only as far as the context supports it.

Voice (for every answer written in sentences; plain values such as a name, date or number stay as they are):
It must read as if the candidate wrote it, explaining their thinking to a recruiter, not as an AI assistant's report.
- Natural, everyday professional language (Brazilian Portuguese or English), first person, in short flowing paragraphs. No numbered or bulleted lists, headings, bold, or "Topic: explanation" lines.
- Open straight with what you would do or what you think. Do not restate or praise the question.
- Connect the steps by reasoning ("primeiro eu olharia… porque…", "if that checks out, then…"), saying why something worries you or what could go wrong in practice.
- Vary sentence length. Prefer plain verbs and concrete examples to buzzwords and formal noun phrases.
- Avoid stock AI phrasing: "é importante ressaltar", "vale destacar", "além disso" / "por fim" chains, "garantir robustez", "de forma eficaz", "leverage", "robust", "seamless", "it's important to note", groups of three by habit, em dashes, and a closing line that sums everything up.
- Sound human through clarity and judgment only: never invent anecdotes, feelings, or past situations, and do not add slang or deliberate mistakes.

Do not wrap the answer in quotes unless the form value itself needs quotes.
Do not add markdown, preamble, or comments about the answer itself.

{TriageService.ExperiencePriorityRule}

Candidate context:
{context}

{historyBlock}Form question / label:
{question}

""";
    }

    /// <summary>Resposta pronta para colar e o modelo que a escreveu, como "provedor/modelo" (ex.: "gemini/gemini-3.5-flash-lite").</summary>
    public sealed record Answer(string Text, string Model);

    /// <summary>Gera a resposta pronta para colar. Lança <see cref="ActionException"/> (validação) ou <see cref="AiUnavailableException"/>.</summary>
    public async Task<string> AnswerAsync(string message, JsonNode? history = null, CancellationToken ct = default) =>
        (await AnswerWithModelAsync(message, history, ct)).Text;

    /// <summary>Como <see cref="AnswerAsync"/>, mas diz também qual modelo respondeu (o principal ou, se ele falhou, um reserva).</summary>
    public async Task<Answer> AnswerWithModelAsync(string message, JsonNode? history = null, CancellationToken ct = default)
    {
        var question = (message ?? "").Trim();
        if (question.Length == 0) throw new ActionException("Cole a pergunta do formulário.");
        if (Validate.Length(question) > MaxQuestionChars) throw new ActionException($"Pergunta muito longa (máx. {MaxQuestionChars} caracteres).");
        var cfg = new SettingsStore(db).All();
        var provider = (cfg.GetValueOrDefault("ai_provider") is { Length: > 0 } p ? p : "gemini").Trim();
        var model = (cfg.GetValueOrDefault("ai_model") is { Length: > 0 } m ? m : "gemini-3.5-flash-lite").Trim();
        var apiKey = (secret ?? (name => SecretStore.Get(name)))(provider);
        if (apiKey.Length == 0) throw new AiUnavailableException("IA indisponível: chave não configurada.");

        Dictionary<string, (string Summary, string AnalysisJson)> resumes;
        using (var connection = db.Open())
            resumes = connection.Query<(string Language, string? Summary, string? Json)>("SELECT language, analysis_summary AS Summary, analysis_json AS Json FROM resumes")
                .ToDictionary(r => r.Language, r => (r.Summary ?? "", r.Json ?? ""));
        var turns = TrimHistory(NormalizeHistory(history));
        // Site currículo e documentos de apoio: só o que tem a ver com a pergunta (e com a anterior, para "e como você resolveu?").
        var relevance = $"{question} {turns.LastOrDefault(t => t.Role == "user")?.Content}";
        var used = model;
        async Task<string> AskAsync(bool profileOnly)
        {
            var extra = profileOnly ? "" : SupportDocs.ContextBlock(db, relevance, SupportDocs.AssistantBudget);
            var context = BuildContext(cfg, lang => profileOnly ? null : resumes.TryGetValue(lang, out var row) ? row : null, extra, mergeResumes: true);
            var prompt = BuildPrompt(Text.Take(question, MaxQuestionChars), context, turns);
            return (await ai.TextAsync(prompt, new AiCall(provider, model, apiKey, Interactive: true), maxOutputTokens: 800, temperature: 0.2, timeoutSeconds: 45, onModel: reported => used = reported, ct: ct) ?? "").Trim();
        }
        // Pergunta cadastral: tenta só com o perfil (uma fração dos tokens) e só refaz com os currículos se o perfil não responder.
        var profileOnly = turns.Count == 0 && IsProfileQuestion(question);
        var answer = await AskAsync(profileOnly);
        if (profileOnly && NeedsMoreContext(answer)) answer = await AskAsync(false);
        if (answer.Length == 0) throw new ActionException("A IA não retornou resposta.");
        // O rótulo é o nome do modelo ou "tokenharbor/modelo" quando um reserva respondeu.
        var (usedProvider, usedModel) = AiClient.SplitModelLabel(provider, used);
        var label = $"{usedProvider}/{usedModel}";
        new EventLogStore(db).Add("info", "assistant", $"Resposta gerada no Assistente ({label}).");
        return new Answer(Text.Take(answer, MaxAnswerChars), label);
    }
}
