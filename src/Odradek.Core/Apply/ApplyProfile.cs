using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Data;

namespace Odradek.Core.Apply;

/// <summary>
/// Os dados do candidato que a candidatura automática pode escrever num campo, cada um com um id. A IA só cita o id; o valor sai daqui,
/// então nada que ela invente chega ao formulário. Fontes: o perfil do painel (Configurações → Perfil), o perfil da extensão sincronizado
/// (<see cref="SettingKey"/>) e as respostas que o usuário já deu a perguntas de formulário (<see cref="ApplyStore.UserAnswers"/>).
/// </summary>
public static class ApplyProfile
{
    /// <summary>Configuração com o perfil da extensão: <c>{profile, educations, fields, whitelist, phoneFormats}</c>, como o <c>fill-runner.js</c> usa.</summary>
    public const string SettingKey = "extension_profile_json";
    private const string SalaryKey = "salaryExpectation";

    private static readonly (string Key, string Label)[] PanelFields =
    [
        ("candidate_name", "Full name"), ("candidate_email", "Email"), ("candidate_phone", "Phone"), ("candidate_phone_country_code", "Phone country code"),
        ("candidate_linkedin", "LinkedIn URL"), ("candidate_city", "City"), ("candidate_state", "State"), ("candidate_country", "Country"),
        ("candidate_street", "Street address"), ("candidate_postal_code", "Postal code"), ("candidate_current_company", "Current company"),
        ("candidate_cpf", "CPF / tax ID"), ("portfolio_profile_url", "Portfolio / website"),
    ];

    // Identidade: "not_informed" vira a opção "prefiro não informar" do formulário, nunca um palpite.
    private static readonly (string Key, string Label)[] DiversityFields =
    [
        ("candidate_gender", "Gender (self-declared)"), ("candidate_race", "Race / ethnicity (self-declared)"), ("candidate_lgbtq", "LGBTQIA+ (self-declared)"),
        ("candidate_pcd", "Person with disability (self-declared)"),
    ];

    /// <summary>Lê o perfil sincronizado da extensão (objeto vazio quando não há).</summary>
    public static JsonObject ExtensionProfile(IReadOnlyDictionary<string, string> cfg)
    {
        var raw = cfg.GetValueOrDefault(SettingKey) ?? "";
        if (raw.Trim().Length == 0) return [];
        try { return JsonNode.Parse(raw) as JsonObject ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Fatos diretos (valores prontos para um campo), na ordem em que a IA os vê.</summary>
    public static List<CandidateFact> Facts(IReadOnlyDictionary<string, string> cfg, IEnumerable<(long Id, string Question, string Answer)> answers, string coverLetter = "")
    {
        var facts = new List<CandidateFact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string id, string label, string? value)
        {
            var text = (value ?? "").Trim();
            if (text.Length == 0 || !seen.Add(id)) return;
            facts.Add(new CandidateFact(id, label, text));
        }

        foreach (var (key, label) in PanelFields) Add($"cfg:{key}", label, cfg.GetValueOrDefault(key));
        var name = (cfg.GetValueOrDefault("candidate_name") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (name.Length > 0) Add("cfg:first_name", "First name", name[0]);
        if (name.Length > 1) Add("cfg:last_name", "Last name", string.Join(' ', name[1..]));
        var contract = cfg.GetValueOrDefault("candidate_contract_type") ?? "";
        if (contract is not ("" or "ask")) Add("cfg:candidate_contract_type", "Preferred contract type", contract == "employee" ? "Employee (CLT)" : contract == "contractor" ? "Contractor (PJ)" : contract);
        foreach (var (key, label) in DiversityFields)
        {
            var value = cfg.GetValueOrDefault(key) ?? "";
            Add($"cfg:{key}", label, value == "not_informed" ? "Prefer not to say" : value);
        }

        var extension = ExtensionProfile(cfg);
        if (extension["profile"] is JsonObject profile)
        {
            var labels = (extension["fields"] as JsonArray)?.OfType<JsonObject>()
                .ToDictionary(f => Text.PyStr(f["key"]), f => Text.PyStr(f["label"]), StringComparer.Ordinal) ?? [];
            foreach (var (key, node) in profile)
                if (key != SalaryKey && node is JsonValue v && v.TryGetValue<string>(out var value))
                    Add($"ext:{key}", labels.TryGetValue(key, out var label) && label.Length > 0 ? label : key, value);
        }
        if (extension["educations"] is JsonArray educations)
        {
            var index = 0;
            foreach (var entry in educations.OfType<JsonObject>())
            {
                index++;
                foreach (var (property, node) in entry)
                    if (node is JsonValue v && v.TryGetValue<string>(out var value)) Add($"edu:{index}:{property}", $"Education {index} {property}", value);
            }
        }

        foreach (var (id, question, answer) in answers.Where(a => !SensitiveFields.IsSalaryQuestion(a.Question) && !a.Question.StartsWith(ApplyStore.PersonalPrefix, StringComparison.Ordinal))) Add($"answer:{id}", $"Your saved answer to: {Text.Take(question, 160)}", answer);
        if (coverLetter.Trim().Length > 0) Add("cover_letter", "Cover letter for this job", coverLetter);
        return facts;
    }

    /// <summary>Carta de apresentação já gerada para a vaga (vazio se não houver).</summary>
    public static string CoverLetter(Database db, long jobId)
    {
        using var connection = db.Open();
        return connection.ExecuteScalar<string?>("SELECT body FROM cover_letters WHERE job_id=@jobId", new { jobId }) ?? "";
    }
}
