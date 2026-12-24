using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Collector;
using Odradek.Core.Data;

namespace Odradek.Core.Tests;

/// <summary>Greenhouse, Lever e Ashby pelos actors da Fantastic.jobs: entrada, planejamento, custo, normalização e migração.</summary>
public class AtsBoardsTests
{
    private const string UsageOk = """{"data":{"totalUsageCreditsUsdAfterVolumeDiscount":1.5,"usageCycle":{"startAt":"2026-11-01T00:00:00.000Z","endAt":"2026-11-30T23:59:59.999Z"}}}""";

    private static readonly string[] AtsIds = ["fantastic-jobs~greenhouse-jobs-api", "fantastic-jobs~lever-co-jobs-api", "fantastic-jobs~ashby-jobs-api"];

    private static (TempDb T, RouteHandler Http, JobSources Sources) Setup(string actorId, Dictionary<string, string> settings, string items)
    {
        var t = new TempDb();
        var http = new RouteHandler()
            .On("GET", "users/me/usage/monthly", UsageOk)
            .On("POST", $"actors/{actorId}/runs", """{"data":{"id":"run1","status":"READY","defaultDatasetId":"ds1"}}""")
            .On("GET", "actor-runs/run1", """{"data":{"status":"SUCCEEDED","defaultDatasetId":"ds1"}}""")
            .On("GET", "datasets/ds1/items?clean=1", items);
        var all = new Dictionary<string, string> { ["apify_actors_json"] = new JsonArray(ApifyActors.AtsJobsActor(actorId, "Ashby")).ToJsonString() };
        foreach (var (key, value) in settings) all[key] = value;
        new SettingsStore(t.Db).SetMany(all);
        var sources = new JobSources(t.Db, new ApifyClient(new HttpClient(http)), name => name == "apify_token" ? "TOKEN-1" : "",
            apifyOptions: new ApifyClient.Options(TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(30)));
        return (t, http, sources);
    }

    private static string MainFilter(params string[] keywords) =>
        LinkedInFilters.ValidateForm(new JsonObject { ["name"] = "Software Engineer", ["keywords"] = new JsonArray(keywords.Select(k => (JsonNode?)k).ToArray()), ["experience_levels"] = new JsonArray(3, 4) }.ToJsonString(), "main");

    // O formato real do dataset da Fantastic.jobs (campos que a coleta lê).
    private const string AshbyItems = """
        [{"id":111,"title":"Senior Backend Engineer","organization":"Acme","date_posted":"2026-12-09T10:00:00","locations_normalized":["San Francisco, California, United States"],"ai_work_arrangement":"Remote OK","ai_remote_location_normalized":["United States"],"url":"https://jobs.ashbyhq.com/acme/111","description_text":"Build APIs in Go.","source":"ashby"},
         {"id":112,"title":"Platform Engineer","organization":"Globex","date_posted":"2026-12-10T08:30:00","locations_normalized":null,"ai_work_arrangement":"Remote Solely","url":"https://jobs.ashbyhq.com/globex/112","description_text":"Kubernetes.","source":"ashby"},
         {"id":113,"title":"Backend Developer","organization":"Initech","date_posted":"2026-12-08T00:00:00","locations_normalized":["London, England, United Kingdom","Berlin, Berlin, Germany"],"ai_work_arrangement":"Remote OK","url":"https://jobs.ashbyhq.com/initech/113","description_text":"Python.","source":"ashby"},
         {"id":114,"title":"Old Backend Role","organization":"Hooli","date_posted":"2026-10-01T00:00:00","date_valid_through":"2026-11-01T00:00:00","locations_normalized":[],"ai_work_arrangement":"Remote Solely","url":"https://jobs.ashbyhq.com/hooli/114","description_text":"Fechada."},
         {"id":115,"title":"Backend Engineer","organization":"Umbrella","date_posted":"2026-12-07T00:00:00","locations_alt":"Lisbon","ai_work_arrangement":"Hybrid","url":"https://jobs.ashbyhq.com/umbrella/115","description_text":"Java."}]
        """;

    [Fact]
    public void The_default_list_carries_the_three_ats_actors_with_the_schema_minimum_and_no_location_placeholder()
    {
        var ats = ApifyActors.Defaults().Where(a => AtsIds.Contains(a["id"]!.GetValue<string>())).ToList();
        Assert.Equal(AtsIds, ats.Select(a => a["id"]!.GetValue<string>()).ToList());
        Assert.Equal(["Greenhouse", "Lever", "Ashby"], ats.Select(a => a["label"]!.GetValue<string>()).ToList());
        foreach (var actor in ats)
        {
            var template = actor["input_template"]!.AsObject();
            Assert.Equal(200, template["limit"]!.GetValue<int>()); // mínimo do schema do actor: a quantidade do painel limita pelo maxItems, não por aqui
            Assert.Equal("{{keyword}}", template["titleSearch"]![0]!.GetValue<string>());
            Assert.Equal(["Remote OK", "Remote Solely"], template["aiWorkArrangementFilter"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());
            Assert.True(LinkedInSearch.CustomActorUsesSearchPlaceholders(actor));
            Assert.False(LinkedInSearch.CustomActorUsesLocation(actor));
            Assert.True(actor["search_remote"]!.GetValue<bool>());
        }
    }

    [Fact]
    public void Actor_settings_survive_the_load_and_defaults_json_round_trip()
    {
        var cfg = new Dictionary<string, string> { ["apify_actors_json"] = ApifyActors.DefaultsJson(), ["apify_job_count"] = "30" };
        var loaded = ApifyActors.Load(cfg);
        var ashby = loaded.Single(a => a["id"]!.GetValue<string>() == "fantastic-jobs~ashby-jobs-api");
        Assert.True(ashby["search_remote"]!.GetValue<bool>());
        Assert.Equal(ApifyActors.AtsItemPriceCeilingUsd, ashby["item_price_usd"]!.GetValue<double>());
        Assert.Equal(30, ashby["count"]!.GetValue<int>());
        var linkedin = loaded.First();
        Assert.False(linkedin["search_remote"]!.GetValue<bool>());
        Assert.Null(linkedin["item_price_usd"]);
    }

    [Fact]
    public void An_ats_actor_plans_one_run_per_keyword_and_never_repeats_the_same_search_per_location()
    {
        var actor = ApifyActors.AtsJobsActor(AtsIds[0], "Greenhouse");
        actor["count"] = 30;
        var filter = JsonNode.Parse(MainFilter("Backend Developer", "Platform Engineer"))!.AsObject();
        var runs = LinkedInSearch.PlanApifyRuns([actor], filter, null, [], 70, 7, ["remote", "brazil", "Belo Horizonte"], ["software engineer"]);
        Assert.Equal(2, runs.Count); // 2 cargos × 1 local (e não × 3 locais, que repetiriam a mesma busca paga)
        Assert.Equal(["Backend Developer", "Platform Engineer"], runs.Select(r => r.Actor["_ctx"]!["keyword"]!.GetValue<string>()).ToList());
        Assert.All(runs, r => Assert.Equal("remote", r.Actor["_ctx"]!["location"]!.GetValue<string>()));

        var withLocation = ApifyActors.IndeedActor();
        Assert.Equal(6, LinkedInSearch.PlanApifyRuns([withLocation], filter, null, [], 70, 7, ["remote", "brazil", "Belo Horizonte"], ["x"]).Count); // quem usa o local segue por local
    }

    [Fact]
    public void The_charge_cap_follows_the_requested_quantity_and_only_applies_to_actors_with_a_known_price()
    {
        var ats = ApifyActors.AtsJobsActor(AtsIds[2], "Ashby");
        Assert.Equal("&maxTotalChargeUsd=0.085", ApifyClient.ChargeCap(ats, 30)); // 30 × 0,0025 + 0,01 da taxa de início
        Assert.Equal("&maxTotalChargeUsd=0.260", ApifyClient.ChargeCap(ats, 100));
        Assert.Equal("", ApifyClient.ChargeCap(ApifyActors.IndeedActor(), 30));
        ats["item_price_usd"] = -1;
        Assert.Equal("", ApifyClient.ChargeCap(ats, 30));
    }

    [Fact]
    public async Task A_greenhouse_search_sends_the_keyword_with_the_cost_cap_and_returns_remote_jobs_the_triage_can_read()
    {
        var (t, http, sources) = Setup(AtsIds[2], new() { ["apify_job_count"] = "30", ["linkedin_main_filter_json"] = MainFilter("Backend Developer"),
            ["locations"] = "remote, brazil", ["candidate_country"] = "Brasil", ["candidate_city"] = "Belo Horizonte" }, AshbyItems);
        using var _ = t;
        var jobs = await sources.Apify(CancellationToken.None).ToListAsync();

        var post = Assert.Single(http.Requests, r => r.Method == "POST"); // um cargo, um local: uma execução só
        Assert.Contains("actors/fantastic-jobs~ashby-jobs-api/runs?maxItems=30&maxTotalChargeUsd=0.085", post.Url);
        var input = JsonNode.Parse(post.Body!)!.AsObject();
        Assert.Equal(200, input["limit"]!.GetValue<int>());
        Assert.Equal(["Backend Developer"], input["titleSearch"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());
        Assert.False(input.ContainsKey("locationSearch"));

        Assert.Equal(["Senior Backend Engineer", "Platform Engineer", "Backend Developer", "Backend Engineer"], jobs.Select(j => j.Title).ToList()); // a vaga com prazo vencido sai
        var first = jobs[0];
        Assert.Equal(("111", "Acme", "Remote (United States)", "Build APIs in Go.", "https://jobs.ashbyhq.com/acme/111", "2026-12-09T10:00:00"),
            (first.SourceId, first.Company, first.Location, first.Description, first.Url, first.PostedAt));
        Assert.StartsWith("Apify:Ashby", first.Source);
        Assert.Equal("Remote", jobs[1].Location); // remota sem lugar nenhum: sem restrição para a elegibilidade barrar
        Assert.Equal("Remote (London, England, United Kingdom, Berlin, Berlin, Germany)", jobs[2].Location); // sem restrição declarada, vale onde a empresa a lista
        Assert.All(jobs, j => Assert.Equal("1", j.SearchRemote)); // o local solto do quadro não vira presencial
    }

    [Fact]
    public async Task Without_an_active_filter_the_ats_jobs_are_still_marked_remote()
    {
        var (t, _, sources) = Setup(AtsIds[0], new() { ["apify_job_count"] = "20", ["keywords"] = "backend developer", ["locations"] = "remote" }, AshbyItems);
        using var _ = t;
        var jobs = await sources.Apify(CancellationToken.None).ToListAsync();
        Assert.NotEmpty(jobs);
        Assert.All(jobs, j => Assert.Equal("1", j.SearchRemote));
    }

    [Fact]
    public void Normalizing_ats_items_reads_the_fantastic_jobs_fields_and_drops_the_expired_ones()
    {
        var items = JsonNode.Parse(AshbyItems)!.AsArray().ToList();
        var jobs = ApifyItems.Normalize(items, "Lever");
        Assert.Equal(4, jobs.Count);
        Assert.Equal("Lisbon", jobs[3].Location); // híbrida: o local da empresa, sem "Remote"
        Assert.Equal("Umbrella", jobs[3].Company);
        Assert.Equal("Java.", jobs[3].Description);
    }

    [Fact]
    public void Real_ashby_items_from_a_live_run_map_to_remote_jobs_with_their_region()
    {
        // Dois itens do dataset de uma execução real (11/12/2026), descrições cortadas.
        var items = JsonNode.Parse("""
            [{"id":2508199421,"date_posted":"2026-12-07T00:00:00","title":"Backend Developer","organization":"Doit","date_valid_through":null,"locations_alt":null,"url":"https://jobs.ashbyhq.com/doit/c81168ce-4a20-4628-90dc-73c1294dafe3","locations_normalized":["United States"],"ai_work_arrangement":"Remote Solely","ai_remote_location_normalized":["United States"],"description_text":"About Doit\nWe are focused on reinventing how people spend."},
             {"id":2258474165,"date_posted":"2026-12-07T00:00:00","title":"Backend Developer","organization":"BJAK","date_valid_through":null,"locations_alt":null,"url":"https://jobs.ashbyhq.com/bjakcareer/b75e432f-888a-414a-87a5-b525d6d58a","locations_normalized":["Spain"],"ai_work_arrangement":"Remote OK","ai_remote_location_normalized":["Spain"],"description_text":"About BJAK"}]
            """)!.AsArray().ToList();
        var jobs = ApifyItems.Normalize(items, "Ashby");
        Assert.Equal(["Remote (United States)", "Remote (Spain)"], jobs.Select(j => j.Location).ToList());
        Assert.Equal(["2508199421", "2258474165"], jobs.Select(j => j.SourceId).ToList());
        Assert.Equal(["Doit", "BJAK"], jobs.Select(j => j.Company).ToList());
        Assert.StartsWith("About Doit", jobs[0].Description);
    }

    [Fact]
    public void The_ats_actors_join_a_default_only_list_once_keeping_what_the_user_edited_and_skip_other_lists()
    {
        var before = new JsonArray(ApifyActors.Defaults().Where(a => !AtsIds.Contains(a["id"]!.GetValue<string>())).Select(a => (JsonNode?)a).ToArray());
        Assert.Equal(6, before.Count);
        before[0]!["count"] = 40; // quantidade escolhida
        before[1]!["enabled"] = false; // Indeed desligado à mão
        var updated = JsonNode.Parse(ApifyActors.WithAtsBoards(before.ToJsonString())!)!.AsArray();
        Assert.Equal(9, updated.Count);
        Assert.Equal(40, updated[0]!["count"]!.GetValue<int>());
        Assert.False(updated[1]!["enabled"]!.GetValue<bool>());
        Assert.Equal(AtsIds, updated.Skip(6).Select(n => n!["id"]!.GetValue<string>()).ToList());

        Assert.Null(ApifyActors.WithAtsBoards(updated.ToJsonString())); // já tem: nada a acrescentar
        Assert.Null(ApifyActors.WithAtsBoards("""[{"id":"curious_coder~linkedin-jobs-scraper"},{"id":"alguem~outro-actor"}]""")); // lista própria
        Assert.Null(ApifyActors.WithAtsBoards("não é json"));
        Assert.Null(ApifyActors.WithAtsBoards("[]"));
    }

    [Fact]
    public void The_database_migration_adds_the_ats_actors_once_and_a_removed_one_stays_removed()
    {
        using var t = new TempDb();
        var settings = new SettingsStore(t.Db);
        Assert.Contains("fantastic-jobs~greenhouse-jobs-api", settings.Get("apify_actors_json")); // banco novo já nasce com eles
        void Reopen(string saved, bool again = true)
        {
            using (var c = t.Db.Open())
            {
                c.Execute("UPDATE settings SET value=@saved WHERE key='apify_actors_json'", new { saved });
                if (again) c.Execute("DELETE FROM settings WHERE key='ats_boards_actors_v1_migrated'");
            }
            t.Db.Initialize();
        }
        var before = new JsonArray(ApifyActors.Defaults().Take(6).Select(a => (JsonNode?)a).ToArray()).ToJsonString();
        Reopen(before);
        Assert.Equal(AtsIds, JsonNode.Parse(settings.Get("apify_actors_json")!)!.AsArray().Skip(6).Select(n => n!["id"]!.GetValue<string>()).ToList());

        var withoutLever = new JsonArray(ApifyActors.Defaults().Where(a => a["id"]!.GetValue<string>() != AtsIds[1]).Select(a => (JsonNode?)a).ToArray()).ToJsonString();
        Reopen(withoutLever, again: false); // já migrado: quem tirou o Lever não o vê voltar
        Assert.DoesNotContain("lever-co", settings.Get("apify_actors_json"));
    }
}
