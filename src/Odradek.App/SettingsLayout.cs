using Odradek.Core;

namespace Odradek.App;

/// <summary>Como um valor é mostrado: texto, ligado/desligado, segredo (só "configurada") ou opção de lista.</summary>
public enum FieldKind { Text, Toggle, Secret, Select, Filter, Sources, Providers, Actors }

public sealed record SettingField(string Key, string Label, FieldKind Kind = FieldKind.Text, string Secret = "", (string Value, string Label)[]? Options = null, string Help = "");

/// <summary>Uma seção; <paramref name="Help"/>, quando há, aparece no marcador (?) ao lado do título.</summary>
public sealed record SettingSection(string Title, string Help, SettingField[] Fields)
{
    /// <summary>O guia que o botão "Guia passo a passo" da seção abre (um id de <see cref="Guides"/>); vazio = sem botão.</summary>
    public string Guide { get; init; } = "";
}

public sealed record SettingTab(string Label, SettingSection[] Sections);

/// <summary>Abas e seções de Configurações (mesmos títulos e rótulos de <c>Settings.tsx</c>); só leitura nesta fase.</summary>
public static class SettingsLayout
{
    /// <summary>Na seção da IA o guia depende do provedor escolhido.</summary>
    public const string AiGuide = "ia";

    private static readonly (string, string) NotInformed = ("not_informed", "Prefiro não informar");

    public static readonly SettingTab[] Tabs =
    [
        new("Busca",
        [
            new("Filtro principal", "A busca da sua área de maior experiência; sem ele a coleta no LinkedIn não roda. A IA o gera a partir dos currículos analisados e só o troca quando você pede.",
                [new("linkedin_main_filter_json", "", FieldKind.Filter)]) { Guide = Guides.Filters },
            new("Filtro secundário", "Opcional: uma área de reserva, menos afetada por crises. A IA o gera a partir dos currículos analisados e só o troca quando você pede.",
                [new("linkedin_secondary_filter_json", "", FieldKind.Filter), new("secondary_area_hint", "Dica da área para a IA")]) { Guide = Guides.Filters },
            new("Fontes de vagas", "",
                [new("sources", "Onde buscar", FieldKind.Sources), new("apify_monthly_credit_limit_usd", "Limite mensal do Apify (USD)"),
                 new("keywords", "Palavras-chave"), new("title_blocklist", "Ignorar vagas cujo título contém (sem gastar IA)"), new("adzuna_countries", "Países do Adzuna")]),
            new("Actors do Apify",
                "Cada actor é um cartão separado: ligue, desligue, remova ou adicione sem mexer nos outros. Ao salvar, o app junta todos em uma só lista, e é ela que a coleta lê. Desligado, o actor fica guardado e não roda nem gasta créditos.",
                [new("apify_actors_json", "", FieldKind.Actors)]) { Guide = Guides.Actors },
            new("Alcance", "",
                [new("linkedin_max_age_days", "Idade máxima das vagas do LinkedIn (dias)"), new("linkedin_preferred_countries", "Países ou regiões preferidos (até 5)",
                     Help: "Buscados primeiro, na ordem escrita. Aceita país ou região (Europa, União Europeia), com a sua cidade entre parênteses. Ex.: Brasil (Belo Horizonte), Estados Unidos, Canadá, Europa."),
                 new("geo_eligibility_enabled", "Respeitar elegibilidade geográfica", FieldKind.Toggle,
                     Help: "Barra vagas que não servem de onde você mora: restrição explícita a candidatos, presencial ou híbrido no exterior, ou presencial/híbrido fora da sua cidade."),
                 new("geo_accept_visa_sponsorship", "Aceitar vagas no exterior com patrocínio de visto", FieldKind.Toggle,
                     Help: "Vale com a elegibilidade geográfica ligada. Se o anúncio oferece patrocínio de visto, a vaga no exterior passa mesmo presencial ou híbrida, e a falta de autorização de trabalho não a barra. Os países preferidos passam a ser buscados em qualquer modelo, o que pode gastar mais créditos do Apify."),
                 new("geo_restriction_warning_only", "Restrição de candidatos por local: só avisar", FieldKind.Toggle,
                     Help: "Vale com a elegibilidade geográfica ligada. Vaga limitada a quem mora em outro lugar (ex.: só EUA, só São Paulo) não é barrada por isso: a triagem mostra um aviso com o trecho do anúncio. Os outros bloqueios continuam, como falta de autorização de trabalho e presencial ou híbrida fora da sua cidade."),
                 new("linkedin_search_worldwide", "Buscar também em \"Worldwide\"", FieldKind.Toggle, Help: "Traz vagas remotas de qualquer país.")]),
            new("Avançado", "",
                [new("locations", "Locais extras dos actors personalizados"),
                 new("linkedin_main_share", "Fatia do filtro principal (%)", Help: "Quanto da busca no LinkedIn vai para o filtro principal (50 a 95). O resto vai para o secundário."),
                 new("apify_job_count", "Vagas por busca (padrão)", Help: "Vale só para os actors do Apify (LinkedIn, Indeed, sites do Brasil, Greenhouse, Lever e Ashby), a única fonte com cota mensal paga. Cada actor pode ter a sua própria quantidade, em Actors do Apify. Remotive, RemoteOK, Adzuna, Himalayas, Jobicy, We Work Remotely, Working Nomads, Arbeitnow e Hacker News trazem tudo o que o feed oferece, sem esse limite."),
                 new("linkedin_filter_prompt", "Instruções da IA — filtro principal"), new("transferable_prompt", "Instruções da IA — filtro secundário")]),
        ]),
        new("Triagem",
        [
            new("Decisão da IA", "",
                [new("auto_apply", "Triar vagas novas automaticamente após cada coleta", FieldKind.Toggle),
                 new("auto_cover_letter", "Gerar a carta ao aprovar (uma chamada de IA a mais por vaga)", FieldKind.Toggle),
                 new("minimum_match_score", "Nota mínima — área principal (%)"), new("transferable_minimum_score", "Nota mínima — área secundária (%)"),
                 new("job_selection_optimism", "Tolerância da seleção (0 rígido a 100 flexível)")]),
            new("Avançado", "",
                [new("job_selection_prompt", "Instruções da seleção"), new("queue_max_workers", "Triagens simultâneas"),
                 new("triage_reserve_final_below", "Descarte de reserva é definitivo abaixo da nota",
                     Help: "Um descarte feito por modelo de reserva espera o provedor principal confirmar. Abaixo desta nota (padrão 40) ele já vale: confirmar um 12 só gastaria cota. 0 deixa todos esperando."),
                 new("triage_final_providers", "Provedores de reserva com descarte definitivo (ids)",
                     Help: "Ex.: tokenharbor. O descarte feito por um provedor listado vale na hora, sem esperar o principal, em qualquer nota. Ligue só depois de a medição em sombra (abaixo) mostrar que ele concorda com o principal. Vazio: vale a nota acima."),
                 new("ai_shadow_providers", "Medir provedores de reserva em segundo plano (ids)",
                     Help: "Ex.: codex, openrouter. Nas horas ociosas, cada provedor listado avalia vagas que o principal já decidiu, e só a decisão é gravada para comparar (nada muda nas vagas). Serve para ajustar a nota de corte de cada reserva. O resultado aparece em Atividade › Logs a cada 10 vagas. Vazio desliga."),
                 new("ai_shadow_daily_limit", "Vagas medidas por dia, por provedor", Help: "Protege a cota gratuita do provedor medido (padrão 20)."),
                 new("queue_max_attempts", "Tentativas por vaga"), new("queue_ttl_hours", "Validade na fila (horas)", Help: "Um item que ficar esperando além desse prazo expira e é marcado como falha.")]),
            new("Candidatura automática",
                "Cada vaga que vai para “Para revisar” é aberta num navegador em segundo plano e preenchida só com os seus dados e respostas. O andamento fica em Candidaturas.",
                [new("auto_apply_browser", "Candidatar-se automaticamente às vagas aprovadas", FieldKind.Toggle,
                     Help: "Usa o Edge (ou o navegador escolhido abaixo) com um perfil só do Odradek, minimizado na barra de tarefas (clique no ícone para ver a página). Logins vêm do seu navegador pela extensão; captcha ou travamento voltam para você, no seu navegador padrão."),
                 new("apply_confirm_submit", "Pedir minha aprovação antes de enviar", FieldKind.Toggle,
                     Help: "Ligado: a candidatura para no botão de envio e mostra o que foi preenchido e uma captura da página. Desligue quando confiar no resultado."),
                 new("apply_accept_consent", "Marcar consentimentos padrão de privacidade", FieldKind.Toggle,
                     Help: "Ligado: o Assistente responde as perguntas de consentimento (política de privacidade, termos, LGPD) e marca as caixas padrão. Desligado: elas viram uma pergunta para você (e a resposta fica salva)."),
                 new("apply_captcha_ai", "Tentar resolver captchas com a IA", FieldKind.Toggle,
                     Help: "Usa o modelo configurado (Gemini ou OpenAI) e, se ele falhar, os provedores de reserva que aceitarem imagem (Configurações › Contas e chaves). A IA vê o captcha e clica ou digita, no máximo 2 tentativas por candidatura. Costuma passar caixas \"não sou um robô\" e texto distorcido; grades de imagens às vezes; quebra-cabeças quase nunca. Resolver captcha automaticamente viola os termos de muitos sites e pode marcar a sua conta (LinkedIn, Indeed). O que a IA não resolver continua voltando para você."),
                 new("apply_rescue_ai", "Resgate com a IA quando a candidatura travar", FieldKind.Toggle,
                     Help: "Quando a página para de avançar, a IA olha a captura da tela e tenta destravar com uma ação por vez (clicar, rolar, apertar uma tecla, escolher na lista aberta), no máximo 12 ações e 2 resgates por candidatura. Ela só digita ou escolhe valores do seu perfil ou respostas que você já deu; o que não souber vira pergunta para você, e o envio continua passando pela sua aprovação. Gasta mais chamadas de IA, mas só nas candidaturas que travariam."),
                 new("apply_recipes", "Aprender com as candidaturas (receitas)", FieldKind.Toggle,
                     Help: "Anota, por site e por campo, o que funcionou nas candidaturas que chegaram à aprovação ou ao envio (nunca o valor digitado nem o envio). Uma receita só conta depois de 2 vagas diferentes. O resto só é comparado com o que a IA decide, no log de cada candidatura (\"Receitas (sombra)\"). A única coisa executada por receita é o clique de navegação numa página de vaga (\"Candidatar-se\"), sem chamar a IA; se a página não mudar, a IA decide o passo e a receita perde confiança (3 falhas a desligam)."),
                 new("apply_blocklist", "Empresas e domínios bloqueados (golpe)",
                     Help: "Um por linha: o nome exato da empresa ou o domínio (ex.: exemplo.com). A candidatura para antes de preencher."),
                 new("apply_daily_cap", "Limite diário de candidaturas"),
                 new("apply_daily_cap_linkedin", "Limite diário no LinkedIn", Help: "O LinkedIn e o Indeed restringem contas que se candidatam rápido demais; mantenha baixo."),
                 new("apply_daily_cap_indeed", "Limite diário no Indeed"),
                 new("apply_min_gap_minutes", "Intervalo mínimo entre candidaturas (min)"),
                 new("apply_browser_headless", "Sem janela (headless)", FieldKind.Toggle,
                     Help: "Alguns sites bloqueiam navegadores sem janela. Desligado, a janela fica minimizada na barra de tarefas: clique no ícone para ver a página quando quiser."),
                 new("apply_browser_path", "Navegador da automação (caminho do .exe)", Help: "Vazio = Microsoft Edge. Ex.: C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe")]),
        ]),
        new("Perfil",
        [
            new("Contato", "",
                [new("candidate_name", "Nome"), new("candidate_email", "E-mail"),
                 new("candidate_phone_country_code", "DDI", Help: "Ex.: 55 (o + é opcional). Fica à parte porque alguns sites têm um campo só para ele."),
                 new("candidate_phone", "Telefone", Help: "Sem o código do país (ex.: 11 99999-0000). Se começar com +, vale o código que ele já traz."),
                 new("candidate_linkedin", "LinkedIn"), new("candidate_current_company", "Empresa atual"), new("candidate_cpf", "CPF")]),
            new("Endereço", "A cidade e o país definem a elegibilidade geográfica e onde o LinkedIn é pesquisado.",
                [new("candidate_city", "Cidade"), new("candidate_state", "Estado"), new("candidate_country", "País"),
                 new("candidate_postal_code", "CEP"), new("candidate_street", "Endereço")]),
            new("Pretensão e contratação", "",
                [new("salary_expectation_brl", "Pretensão CLT (BRL)"), new("salary_expectation_usd", "Pretensão (USD)"),
                 new("candidate_contract_type", "Contratação preferida", FieldKind.Select,
                     Options: [("employee", "CLT / efetivo"), ("contractor", "PJ / contractor"), ("ask", "Perguntar")])]),
            new("Experiência para a IA", "Informações sobre você que a IA usa na triagem, nas cartas, no Assistente e nos formulários, mesmo que não estejam no currículo. Uma por linha, afirmando ou negando: \"Tenho disponibilidade para viagens\", \"Não tenho CNH B\".",
                [new("candidate_facts_pt", "Fatos sobre você (português)"), new("candidate_facts_en", "Facts about you (English)"),
                 new("portfolio_profile_url", "URL do portfólio")]),
            new("Diversidade (opcional)", "",
                [new("candidate_gender", "Gênero", FieldKind.Select, Options: [NotInformed, ("female", "Mulher"), ("male", "Homem"), ("other", "Outro / não binário")]),
                 new("candidate_race", "Raça / etnia", FieldKind.Select, Options: [NotInformed, ("white", "Branca"), ("black", "Preta"), ("pardo", "Parda"), ("asian", "Amarela / asiática"), ("indigenous", "Indígena")]),
                 new("candidate_pcd", "PCD", FieldKind.Select, Options: [NotInformed, ("no", "Não"), ("yes", "Sim")]),
                 new("candidate_lgbtq", "LGBTQ+", FieldKind.Select, Options: [NotInformed, ("no", "Hétero / cis"), ("gay", "Gay"), ("lesbian", "Lésbica"), ("bisexual", "Bissexual"), ("pansexual", "Pansexual"), ("asexual", "Assexual"), ("other", "Outra"), ("yes", "Sim, genérico")]),
                 new("candidate_diversity_note", "Nota de diversidade")]),
        ]),
        new("Contas e chaves",
        [
            new("Inteligência artificial", "",
                [new("ai_provider", "Provedor", FieldKind.Select, Options: [("gemini", "Gemini"), ("openai", "OpenAI")]),
                 new("ai_model", "Modelo"), new("api_key", "Chave da IA", FieldKind.Secret, Secret: "@provider"),
                 new("ai_primary_decisions", "Usar na triagem e no resgate", FieldKind.Toggle,
                     Help: "A triagem decide quais vagas valem a pena e o resgate destrava candidaturas. Valem já na próxima chamada, sem reiniciar."),
                 new("ai_primary_general", "Usar nas demais funções", FieldKind.Toggle,
                     Help: "Assistente, cartas, filtros, análise de currículo e preenchimento de formulários. Desligue para guardar a cota deste provedor para a triagem.")]) { Guide = AiGuide },
            new("Provedores gratuitos de reserva",
                "Quando o provedor acima falha ou chega ao limite, o app tenta estes, de cima para baixo. Cada um tem duas caixas: triagem e resgate, e demais funções. Ele pula sozinho o que não cabe no limite gratuito de cada um (por minuto, por dia e tamanho do pedido) e mostra o uso de cada um em Uso e cotas. Cada um só entra com a chave salva. Planos gratuitos podem usar o que você envia para treinar modelos, e isso inclui trechos do currículo e das respostas de formulário.",
                [new("ai_providers_json", "", FieldKind.Providers)]),
            new("TokenHarbor", "Chave e modelos do TokenHarbor, que também entra na lista de reserva acima.",
                [new("tokenharbor_api_key", "Chave do TokenHarbor", FieldKind.Secret, Secret: "tokenharbor"),
                 new("tokenharbor_fallback_models", "Modelos (em ordem)")]) { Guide = Guides.TokenHarbor },
            new("Apify e Adzuna", "",
                [new("apify_token", "Apify token", FieldKind.Secret, Secret: "apify_token"),
                 new("adzuna_app_id", "Adzuna App ID", FieldKind.Secret, Secret: "adzuna_app_id"),
                 new("adzuna_app_key", "Adzuna API key", FieldKind.Secret, Secret: "adzuna_app_key")]) { Guide = Guides.Apify },
            new("Backup na nuvem", "Opcional. A cópia roda uma vez por dia e ao sair do app.",
                [new("backup_database_url", "URL do banco", FieldKind.Secret, Secret: "backup_database_url")]),
            new("E-mail (SMTP)", "Usado também para enviar candidaturas a vagas aprovadas que trazem um e-mail de contato.",
                [new("smtp_host", "Servidor"), new("smtp_port", "Porta"), new("smtp_user", "Usuário"), new("smtp_from", "Remetente"),
                 new("smtp_password", "Senha", FieldKind.Secret, Secret: "smtp_password"), new("smtp_use_tls", "Usar TLS", FieldKind.Toggle)]),
            new("Extensão do navegador", "",
                [new("__extension_token_hash__", "Token da extensão", FieldKind.Secret, Secret: "")]),
        ]),
    ];

    /// <summary>Campos de texto longo (várias linhas) na edição.</summary>
    /// <summary>Campos de instruções da IA: vazio no banco significa "usar o padrão"; a tela mostra o texto padrão para ele poder ser lido e editado.</summary>
    public static readonly IReadOnlyDictionary<string, string> PromptDefaults = new Dictionary<string, string>
    {
        ["linkedin_filter_prompt"] = Odradek.Core.Collector.FilterPrompts.DefaultMain,
        ["transferable_prompt"] = Odradek.Core.Collector.FilterPrompts.DefaultSecondary,
        ["job_selection_prompt"] = Odradek.Core.Engines.TriageService.DefaultJobSelectionPrompt,
    };

    public static readonly HashSet<string> MultiLine =
    [
        "keywords", "title_blocklist", "locations", "apify_actors_json", "linkedin_filter_prompt", "transferable_prompt", "job_selection_prompt",
        "candidate_facts_pt", "candidate_facts_en", "candidate_diversity_note", "apply_blocklist",
    ];

    /// <summary>Campos com controle deslizante (mínimo, máximo, padrão).</summary>
    public static readonly Dictionary<string, (int Min, int Max, int Default)> Sliders = new()
    {
        ["linkedin_max_age_days"] = (1, 30, 7), ["job_selection_optimism"] = (0, 100, 75),
    };

    public static readonly (string Id, string Label)[] SourceOptions =
        [("apify", "Apify (LinkedIn e Indeed)"), ("remotive", "Remotive"), ("remoteok", "RemoteOK"), ("adzuna", "Adzuna"),
         ("himalayas", "Himalayas"), ("jobicy", "Jobicy"), ("weworkremotely", "We Work Remotely"), ("workingnomads", "Working Nomads"),
         ("arbeitnow", "Arbeitnow"), ("hn_hiring", "Hacker News: Who is hiring?")];

    /// <summary>Quanto dos requisitos obrigatórios a vaga precisa cobrir para a tolerância dada (curva por trechos de <c>Settings.tsx</c>).</summary>
    public static int Coverage(int value)
    {
        (int X, int Y)[] curve = [(0, 100), (50, 80), (75, 70), (100, 55)];
        for (var i = 1; i < curve.Length; i++)
            if (value <= curve[i].X) return (int)Math.Round(curve[i - 1].Y + (double)(curve[i].Y - curve[i - 1].Y) * (value - curve[i - 1].X) / (curve[i].X - curve[i - 1].X), MidpointRounding.AwayFromZero);
        return curve[^1].Y;
    }

    private static readonly string[] SourceLabels = ["apify=Apify (LinkedIn e Indeed)", "remotive=Remotive", "remoteok=RemoteOK", "adzuna=Adzuna",
        "himalayas=Himalayas", "jobicy=Jobicy", "weworkremotely=We Work Remotely", "workingnomads=Working Nomads", "arbeitnow=Arbeitnow", "hn_hiring=Hacker News: Who is hiring?"];

    /// <summary>Nome e palavras-chave do filtro gerado; se o JSON não for lido, só o tamanho.</summary>
    private static string FilterSummary(string raw)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(raw) is System.Text.Json.Nodes.JsonObject filter)
            {
                var keywords = (filter["keywords"] as System.Text.Json.Nodes.JsonArray ?? []).Select(k => Text.PyStrRaw(k)).Where(k => k.Length > 0).ToList();
                var name = Text.PyStr(filter["name"]);
                var reason = Text.PyStr(filter["reason"]);
                var lines = new List<string> { (name.Length > 0 ? name + ": " : "") + (keywords.Count > 0 ? string.Join(" / ", keywords) : "sem palavras-chave") };
                if (reason.Length > 0) lines.Add(reason);
                return string.Join(Environment.NewLine, lines);
            }
        }
        catch (System.Text.Json.JsonException) { }
        return $"gerado ({raw.Length} caracteres)";
    }

    /// <summary>Nome do segredo no cofre: o da chave da IA depende do provedor escolhido (Gemini quando não há nenhum).</summary>
    public static string SecretName(SettingField field, string? provider) =>
        field.Secret == "@provider" ? (string.IsNullOrEmpty(provider) ? "gemini" : provider.ToLowerInvariant()) : field.Secret;

    /// <summary>O valor como aparece na tela. Segredos nunca são lidos para a tela: só "configurada" ou "não configurada".</summary>
    public static string Display(SettingField field, IReadOnlyDictionary<string, string> values)
    {
        values.TryGetValue(field.Key, out var raw);
        raw ??= "";
        switch (field.Kind)
        {
            case FieldKind.Secret:
                if (field.Key == "__extension_token_hash__") return raw.Length > 0 ? "configurado" : "não gerado";
                return SecretStore.Has(SecretName(field, values.TryGetValue("ai_provider", out var p) ? p : null)) ? "configurada" : "não configurada";
            case FieldKind.Toggle:
                return raw == "1" ? "Ligado" : "Desligado"; // o painel grava sempre "1" ou "0"
            case FieldKind.Select:
                return field.Options?.FirstOrDefault(o => o.Value == raw).Label is { } label ? label : raw;
            case FieldKind.Sources:
                var ids = raw.Split(',').Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length > 0).ToList();
                return ids.Count == 0 ? "—" : string.Join(", ", ids.Select(id => SourceLabels.FirstOrDefault(l => l.StartsWith(id + "=", StringComparison.Ordinal))?.Split('=')[1] ?? id));
            case FieldKind.Filter:
                return raw.Trim().Length == 0 ? "não gerado" : FilterSummary(raw);
            case FieldKind.Providers:
            case FieldKind.Actors:
                return "";
            default:
                if (raw.Length == 0) return "—";
                return raw.Length > 240 ? Text.Take(raw, 240) + $"… ({raw.Length} caracteres)" : raw;
        }
    }
}
