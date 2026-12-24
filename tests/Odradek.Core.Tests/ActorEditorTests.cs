using System.Text.Json.Nodes;
using Odradek.Core.Actions;
using Odradek.Core.Collector;
using Odradek.Core.Data;

namespace Odradek.Core.Tests;

/// <summary>A lista de actors editada cartão a cartão: o que a tela lê, edita e junta em uma só lista.</summary>
public class ActorEditorTests
{
    [Fact]
    public void The_stored_list_is_read_actor_by_actor_keeping_unknown_fields()
    {
        var actors = ApifyActors.ParseStored(ApifyActors.DefaultsJson())!;
        Assert.Equal(9, actors.Count);
        Assert.True(actors[^1]["search_remote"]!.GetValue<bool>()); // campo que a tela não mostra continua no cartão
        Assert.Equal(ApifyActors.Defaults().Count, ApifyActors.ParseStored("  ")!.Count); // vazio = padrão
        Assert.Null(ApifyActors.ParseStored("não é json"));
        Assert.Null(ApifyActors.ParseStored("""[{"id":"a"}, 3]"""));
        Assert.Null(ApifyActors.ParseStored("""{"id":"a"}"""));
    }

    [Fact]
    public void Merging_the_untouched_cards_gives_back_the_same_list_the_collector_reads()
    {
        var stored = ApifyActors.DefaultsJson();
        var cards = ApifyActors.ParseStored(stored)!;
        var edited = cards.Select(c => ApifyActors.WithEdits(c, Text.Truthy(c["enabled"]), c["label"]!.GetValue<string>(), c["id"]!.GetValue<string>(),
            c["count"] is null ? "" : c["count"]!.ToString(), c["input_mode"]!.GetValue<string>() == "custom",
            c["input_template"] is null ? "" : c["input_template"]!.ToJsonString())).ToList();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(stored), JsonNode.Parse(ApifyActors.Merge(edited))));
        Assert.Equal(9, ApifyActors.Load(new Dictionary<string, string> { ["apify_actors_json"] = ApifyActors.Merge(edited) }).Count);
    }

    [Fact]
    public void Editing_one_card_changes_only_that_actor_in_the_merged_list()
    {
        var cards = ApifyActors.ParseStored(ApifyActors.DefaultsJson())!;
        var greenhouse = cards.Single(c => c["label"]!.GetValue<string>() == "Greenhouse");
        var edited = ApifyActors.WithEdits(greenhouse, enabled: false, "Greenhouse (teste)", " fantastic-jobs~greenhouse-jobs-api ", "12", custom: true,
            """{"limit":200,"titleSearch":["{{keyword}}"]}""");
        Assert.False(edited["enabled"]!.GetValue<bool>());
        Assert.Equal("Greenhouse (teste)", edited["label"]!.GetValue<string>());
        Assert.Equal("fantastic-jobs~greenhouse-jobs-api", edited["id"]!.GetValue<string>());
        Assert.Equal(12, edited["count"]!.GetValue<int>());
        Assert.True(edited["search_remote"]!.GetValue<bool>()); // o que a tela não edita fica
        Assert.Equal(["{{keyword}}"], edited["input_template"]!["titleSearch"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());

        var merged = ApifyActors.Load(new Dictionary<string, string> { ["apify_actors_json"] = ApifyActors.Merge(cards.Select(c => ReferenceEquals(c, greenhouse) ? edited : c)) });
        Assert.Equal(["LinkedIn Jobs", "Indeed", "InfoJobs", "Vagas.com", "Gupy", "APInfo", "Greenhouse (teste)", "Lever", "Ashby"], merged.Select(a => a["label"]!.GetValue<string>()).ToList());
        Assert.Equal(["curious_coder~linkedin-jobs-scraper", "misceres~indeed-scraper"], merged.Take(2).Select(a => a["id"]!.GetValue<string>()).ToList());
        Assert.Equal(1, merged.Count(a => !Text.Truthy(a["enabled"]))); // desligar um não mexe nos outros
    }

    [Fact]
    public void A_disabled_actor_is_kept_in_the_list_and_skipped_by_the_collection_plan()
    {
        var cards = ApifyActors.ParseStored(ApifyActors.DefaultsJson())!;
        foreach (var card in cards.Where(c => c["label"]!.GetValue<string>() is "Lever" or "Ashby")) card["enabled"] = false;
        var cfg = new Dictionary<string, string> { ["apify_actors_json"] = ApifyActors.Merge(cards) };
        var loaded = ApifyActors.Load(cfg);
        Assert.Equal(9, loaded.Count); // continuam guardados
        var active = loaded.Where(a => a["enabled"] is null || Text.Truthy(a["enabled"])).ToList();
        Assert.Equal(7, active.Count);
        var filter = JsonNode.Parse(LinkedInFilters.ValidateForm(new JsonObject { ["name"] = "Dev", ["keywords"] = new JsonArray("Backend Developer"), ["experience_levels"] = new JsonArray(3) }.ToJsonString(), "main"))!.AsObject();
        var runs = LinkedInSearch.PlanApifyRuns(active, filter, null, [], 70, 7, ["remote"], ["x"]);
        Assert.DoesNotContain(runs, r => r.Actor["id"]!.GetValue<string>().Contains("lever") || r.Actor["id"]!.GetValue<string>().Contains("ashby"));
        Assert.Contains(runs, r => r.Actor["id"]!.GetValue<string>().Contains("greenhouse"));
    }

    [Fact]
    public void Empty_quantity_falls_back_to_the_panel_default_and_a_linkedin_card_drops_its_template()
    {
        var indeed = ApifyActors.WithEdits(ApifyActors.IndeedActor(), true, "Indeed", "misceres~indeed-scraper", "", custom: true, ApifyActors.IndeedActor()["input_template"]!.ToJsonString());
        Assert.False(indeed.ContainsKey("count"));
        Assert.Equal(30, ApifyActors.Load(new Dictionary<string, string> { ["apify_actors_json"] = ApifyActors.Merge([indeed]), ["apify_job_count"] = "30" })[0]["count"]!.GetValue<int>());
        var asLinkedIn = ApifyActors.WithEdits(indeed, true, "Indeed", "misceres~indeed-scraper", "", custom: false, "ignorado");
        Assert.Equal("linkedin_search", asLinkedIn["input_mode"]!.GetValue<string>());
        Assert.False(asLinkedIn.ContainsKey("input_template"));
    }

    [Fact]
    public void Every_preset_makes_a_valid_actor_except_the_blank_one_which_still_needs_an_id()
    {
        var presets = ApifyActors.Presets();
        Assert.Equal(["LinkedIn Jobs", "Indeed", "InfoJobs (Brasil)", "Vagas.com (Brasil)", "Gupy (Brasil)", "APInfo (Brasil)", "Greenhouse (ATS)", "Lever (ATS)", "Ashby (ATS)", "Personalizado (em branco)"],
            presets.Select(p => p.Label).ToList());
        using var t = new TempDb();
        var settings = new SettingsActions(t.Db);
        foreach (var (_, create) in presets[..^1])
            settings.Save(new Dictionary<string, string> { ["apify_actors_json"] = ApifyActors.Merge([create()]) }); // não lança
        var blank = Assert.Throws<ActionException>(() => settings.Save(new Dictionary<string, string> { ["apify_actors_json"] = ApifyActors.Merge([presets[^1].Create()]) }));
        Assert.Equal("Actor Apify #1 sem id.", blank.Message);
    }

    [Fact]
    public void Saving_refuses_a_bad_quantity_or_a_custom_template_that_is_not_json()
    {
        using var t = new TempDb();
        var settings = new SettingsActions(t.Db);
        string Save(JsonObject actor) => Assert.Throws<ActionException>(() => settings.Save(new Dictionary<string, string> { ["apify_actors_json"] = ApifyActors.Merge([actor]) })).Message;
        var good = ApifyActors.IndeedActor();
        Assert.Equal("Actor Apify #1 (Indeed): a quantidade deve ser um número inteiro de 1 a 100.", Save(ApifyActors.WithEdits(good, true, "Indeed", "misceres~indeed-scraper", "abc", true, good["input_template"]!.ToJsonString())));
        Assert.Equal("Actor Apify #1 (Indeed): a quantidade deve ser um número inteiro de 1 a 100.", Save(ApifyActors.WithEdits(good, true, "Indeed", "misceres~indeed-scraper", "101", true, good["input_template"]!.ToJsonString())));
        Assert.Equal("Actor Apify #1 (Indeed): o modelo da entrada deve ser um JSON válido (objeto ou lista).", Save(ApifyActors.WithEdits(good, true, "Indeed", "misceres~indeed-scraper", "10", true, "{ \"position\": ")));
        settings.Save(new Dictionary<string, string> { ["apify_actors_json"] = ApifyActors.Merge([ApifyActors.WithEdits(good, true, "Indeed", "misceres~indeed-scraper", "10", true, good["input_template"]!.ToJsonString())]) });
        Assert.Equal(10, ApifyActors.Load(new SettingsStore(t.Db).All())[0]["count"]!.GetValue<int>());
    }
}
