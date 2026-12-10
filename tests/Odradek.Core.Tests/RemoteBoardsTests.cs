using System.Text.Json.Nodes;
using Odradek.Core.Collector;

namespace Odradek.Core.Tests;

/// <summary>Quadros de vagas remotas (Himalayas, Jobicy, We Work Remotely, Working Nomads, Arbeitnow, Hacker News).</summary>
public class RemoteBoardsTests
{
    private static (TempDb Db, RouteHandler Http, JobSources Sources) Setup(Action<RouteHandler> routes)
    {
        var t = new TempDb();
        var http = new RouteHandler();
        routes(http);
        return (t, http, new JobSources(t.Db, new ApifyClient(new HttpClient(http)), _ => ""));
    }

    private static async Task<List<CollectedJob>> Collect(JobSources.Provider provider) => await provider(CancellationToken.None).ToListAsync();

    private static string Rss(params string[] items) =>
        $"""<?xml version="1.0" encoding="UTF-8"?><rss version="2.0"><channel><title>x</title>{string.Join("", items)}</channel></rss>""";

    [Fact]
    public void Every_board_is_registered_under_its_settings_key()
    {
        var (t, _, sources) = Setup(_ => { });
        using var _ = t;
        var keys = sources.Providers().Keys;
        foreach (var key in new[] { "himalayas", "jobicy", "weworkremotely", "workingnomads", "arbeitnow", "hn_hiring" }) Assert.Contains(key, keys);
    }

    [Fact]
    public async Task Himalayas_maps_the_job_and_marks_it_remote()
    {
        var (t, http, sources) = Setup(h => h.On("GET", "himalayas.app", """
            {"jobs":[
              {"guid":"https://himalayas.app/j/1","title":"Dev","companyName":"Co","locationRestrictions":["Brazil","Argentina"],"description":"<p>d</p>","applicationLink":"https://himalayas.app/apply/1","pubDate":1796325817},
              {"guid":"https://himalayas.app/j/2","title":"Ops","companyName":"Co2","locationRestrictions":[],"description":"x","applicationLink":"","pubDate":null}]}
            """));
        using var _ = t;
        var jobs = await Collect(sources.Himalayas);
        Assert.Equal(new CollectedJob("Himalayas", "https://himalayas.app/j/1", "Dev", "Co", "Brazil, Argentina", "<p>d</p>", "https://himalayas.app/apply/1", "2026-12-03T19:23:37+00:00", SearchRemote: "1"), jobs[0]);
        Assert.Equal(("Worldwide", "https://himalayas.app/j/2", null), (jobs[1].Location, jobs[1].Url, jobs[1].PostedAt)); // sem restrição, sem link próprio e sem data
        Assert.Single(http.Requests); // menos de uma página cheia: não pede a seguinte
        Assert.All(http.Requests, r => Assert.Equal(ApifyClient.UserAgent, r.UserAgent));
    }

    [Fact]
    public async Task Himalayas_reads_up_to_five_full_pages()
    {
        var page = new JsonObject { ["jobs"] = new JsonArray(Enumerable.Range(0, 20).Select(i => (JsonNode?)new JsonObject { ["guid"] = $"g{i}", ["title"] = $"T{i}", ["applicationLink"] = $"https://h/{i}" }).ToArray()) };
        var (t, http, sources) = Setup(h => h.On("GET", "himalayas.app", page.ToJsonString()));
        using var _ = t;
        Assert.Equal(100, (await Collect(sources.Himalayas)).Count);
        Assert.Equal([0, 20, 40, 60, 80], http.Requests.Select(r => int.Parse(r.Url.Split("offset=")[1])));
    }

    [Fact]
    public async Task Himalayas_keeps_the_pages_it_got_when_a_later_one_fails()
    {
        var page = new JsonObject { ["jobs"] = new JsonArray(Enumerable.Range(0, 20).Select(i => (JsonNode?)new JsonObject { ["guid"] = $"g{i}", ["title"] = $"T{i}", ["applicationLink"] = $"https://h/{i}" }).ToArray()) };
        var (t, _, sources) = Setup(h => h.OnStatus("GET", "himalayas.app", (200, page.ToJsonString()), (503, "fora do ar")));
        using var _ = t;
        var seen = new List<CollectedJob>();
        var error = await Assert.ThrowsAsync<CollectorException>(async () => { await foreach (var job in sources.Himalayas(CancellationToken.None)) seen.Add(job); });
        Assert.Equal("HTTP 503: fora do ar", error.Message);
        Assert.Equal(20, seen.Count); // a primeira página já tinha sido entregue
    }

    [Fact]
    public async Task Jobicy_normalizes_the_region_list()
    {
        var (t, http, sources) = Setup(h => h.On("GET", "jobicy.com", """
            {"jobs":[{"id":"166706","url":"https://jobicy.com/jobs/166706-x","jobTitle":"Engineer","companyName":"Belkins","jobGeo":"Europe,  USA","jobDescription":"<p>d</p>","pubDate":"2026-12-03T16:35:28+00:00"}]}
            """));
        using var _ = t;
        var job = Assert.Single(await Collect(sources.Jobicy));
        Assert.Equal(new CollectedJob("Jobicy", "166706", "Engineer", "Belkins", "Europe, USA", "<p>d</p>", "https://jobicy.com/jobs/166706-x", "2026-12-03T16:35:28+00:00", SearchRemote: "1"), job);
        Assert.Contains("industry=dev", http.Requests[0].Url);
    }

    [Fact]
    public async Task WeWorkRemotely_splits_company_and_title_and_merges_the_category_feeds_without_repeats()
    {
        var feed = Rss(
            """<item><title>Acme: Senior Rails Dev</title><region>USA Only</region><description>&lt;p&gt;Build&lt;/p&gt;</description><pubDate>Fri, 13 Nov 2026 21:41:10 +0000</pubDate><guid>https://wwr/1</guid><link>https://wwr/1</link></item>""",
            """<item><title>No company separator</title><region></region><description>d</description><guid>https://wwr/2</guid><link>https://wwr/2</link></item>""");
        var (t, http, sources) = Setup(h => h.On("GET", "weworkremotely.com", feed));
        using var _ = t;
        var jobs = await Collect(sources.WeWorkRemotely);
        Assert.Equal(5, http.Requests.Count); // uma por categoria
        Assert.Equal(2, jobs.Count); // o mesmo anúncio em várias categorias entra uma vez só
        Assert.Equal(new CollectedJob("We Work Remotely", "https://wwr/1", "Senior Rails Dev", "Acme", "USA Only", "<p>Build</p>", "https://wwr/1", "2026-11-13T21:41:10+00:00", SearchRemote: "1"), jobs[0]);
        Assert.Equal(("No company separator", "", "Worldwide"), (jobs[1].Title, jobs[1].Company, jobs[1].Location));
    }

    [Fact]
    public async Task WeWorkRemotely_survives_one_failed_category_but_not_all_of_them()
    {
        var feed = Rss("""<item><title>Acme: Dev</title><guid>https://wwr/1</guid><link>https://wwr/1</link></item>""");
        var (t, _, sources) = Setup(h => h.OnStatus("GET", "remote-devops-sysadmin-jobs", (503, "fora")).On("GET", "weworkremotely.com", feed));
        using var _ = t;
        Assert.Single(await Collect(sources.WeWorkRemotely));

        var (t2, _, down) = Setup(h => h.OnStatus("GET", "weworkremotely.com", (503, "fora")));
        using var _2 = t2;
        var error = await Assert.ThrowsAsync<CollectorException>(() => Collect(down.WeWorkRemotely));
        Assert.Equal("HTTP 503: fora", error.Message);
    }

    [Fact]
    public async Task WeWorkRemotely_refuses_a_feed_with_a_doctype()
    {
        var hostile = """<?xml version="1.0"?><!DOCTYPE rss [<!ENTITY a "aaaa">]><rss><channel><item><title>&a;: x</title></item></channel></rss>""";
        var (t, _, sources) = Setup(h => h.On("GET", "weworkremotely.com", hostile));
        using var _ = t;
        var error = await Assert.ThrowsAsync<CollectorException>(() => Collect(sources.WeWorkRemotely));
        Assert.StartsWith("Resposta inválida", error.Message);
    }

    [Fact]
    public async Task WorkingNomads_keeps_only_development_and_uses_the_address_as_id()
    {
        var (t, _, sources) = Setup(h => h.On("GET", "workingnomads.com", """
            [{"url":"https://www.workingnomads.com/job/go/1/","title":"Dev","description":"<p>d</p>","company_name":"Lemon","category_name":"Development","location":"Europe, LATAM, APAC","pub_date":"2026-12-03T07:15:02-05:00"},
             {"url":"https://www.workingnomads.com/job/go/2/","title":"Sales","description":"x","company_name":"S","category_name":"Sales","location":"USA","pub_date":"2026-12-03T07:15:02-05:00"},
             {"url":"https://www.workingnomads.com/job/go/3/","title":"No place","description":"x","company_name":"N","category_name":"Development","location":"","pub_date":null}]
            """));
        using var _ = t;
        var jobs = await Collect(sources.WorkingNomads);
        Assert.Equal(["Dev", "No place"], jobs.Select(j => j.Title));
        Assert.Equal(new CollectedJob("Working Nomads", "https://www.workingnomads.com/job/go/1/", "Dev", "Lemon", "Europe, LATAM, APAC", "<p>d</p>", "https://www.workingnomads.com/job/go/1/", "2026-12-03T07:15:02-05:00", SearchRemote: "1"), jobs[0]);
        Assert.Equal("Worldwide", jobs[1].Location);
    }

    [Fact]
    public async Task Arbeitnow_keeps_only_remote_jobs_and_shows_the_city_inside_the_location()
    {
        var (t, _, sources) = Setup(h => h.On("GET", "arbeitnow.com", """
            {"data":[{"slug":"a-1","company_name":"Berlin GmbH","title":"Dev (m/w/d)","description":"<p>d</p>","remote":true,"url":"https://www.arbeitnow.com/jobs/a-1","location":"Berlin","created_at":1796325817},
                     {"slug":"b-2","company_name":"Onsite","title":"Cook","description":"x","remote":false,"url":"https://www.arbeitnow.com/jobs/b-2","location":"Munich","created_at":1796325817},
                     {"slug":"c-3","company_name":"Anywhere","title":"Ops","description":"x","remote":true,"url":"https://www.arbeitnow.com/jobs/c-3","location":"","created_at":1796325817}]}
            """));
        using var _ = t;
        var jobs = await Collect(sources.Arbeitnow);
        Assert.Equal(["Dev (m/w/d)", "Ops"], jobs.Select(j => j.Title));
        Assert.Equal(new CollectedJob("Arbeitnow", "a-1", "Dev (m/w/d)", "Berlin GmbH", "Remote (Berlin)", "<p>d</p>", "https://www.arbeitnow.com/jobs/a-1", "2026-12-03T19:23:37+00:00", SearchRemote: "1"), jobs[0]);
        Assert.Equal("Remote", jobs[1].Location);
    }

    [Fact]
    public async Task HackerNews_reads_the_latest_hiring_thread_and_keeps_only_remote_headers()
    {
        var (t, http, sources) = Setup(h => h
            .On("GET", "search_by_date", """
                {"hits":[{"objectID":"700","title":"Ask HN: Who wants to be hired? (December 2026)"},
                         {"objectID":"600","title":"Ask HN: Who is hiring? (December 2026)"},
                         {"objectID":"500","title":"Ask HN: Who is hiring? (November 2026)"}]}
                """)
            .On("GET", "/items/600", """
                {"children":[
                  {"id":11,"created_at":"2026-12-01T16:02:00.000Z","text":"Tasig | Founding engineer, as an owner | REMOTE (US; East Coast time preferred) | Starting 2027<p>AI agent for small-business financing. Apply at <a href=\"https:&#x2F;&#x2F;tasig.example\">tasig.example</a>"},
                  {"id":12,"created_at":"2026-12-01T16:03:00.000Z","text":"Acme | Remote | Staff &amp; Principal Engineer | Full-time<p>We build things"},
                  {"id":13,"created_at":"2026-12-01T16:04:00.000Z","text":"Onsite Inc | Backend engineer | Berlin, ONSITE<p>Sometimes remote friends visit"},
                  {"id":14,"created_at":"2026-12-01T16:05:00.000Z","text":"Strict | Dev | NO REMOTE, Boston<p>Come to the office"},
                  {"id":15,"created_at":"2026-12-01T16:06:00.000Z","text":null},
                  {"id":16,"created_at":"2026-12-01T16:07:00.000Z","text":"Lonely Header Remote only"},
                  {"id":17,"created_at":"2026-12-01T16:08:00.000Z","text":"Affitor | Intern | ONSITE (hybrid: remote most of the week, in person weekly)<p>x"},
                  {"id":18,"created_at":"2026-12-01T16:09:00.000Z","text":"Furnace | Engineer | Fort Myers, FL (mostly in person, some remote)<p>x"},
                  {"id":19,"created_at":"2026-12-01T16:10:00.000Z","text":"Coveo | Many roles | Hybrid/Remote<p>x"}]}
                """));
        using var _ = t;
        var jobs = await Collect(sources.HackerNewsHiring);
        Assert.Equal(["11", "12", "16"], jobs.Select(j => j.SourceId)); // só remoto no cabeçalho: sem "no remote", onsite, hybrid nem in person
        Assert.Contains("/items/600", http.Requests[1].Url); // a conversa de dezembro, não a de "Who wants to be hired?"
        var first = jobs[0];
        Assert.Equal(("HN Who is hiring", "Tasig", "Founding engineer, as an owner", "REMOTE (US; East Coast time preferred)", "https://news.ycombinator.com/item?id=11", "1"),
            (first.Source, first.Company, first.Title, first.Location, first.Url, first.SearchRemote));
        Assert.Equal("2026-12-01T16:02:00.000Z", first.PostedAt);
        Assert.Contains("AI agent for small-business financing", first.Description); // o comentário inteiro vai como descrição
        Assert.Equal(("Acme", "Staff & Principal Engineer", "Remote"), (jobs[1].Company, jobs[1].Title, jobs[1].Location));
        Assert.Equal(("Lonely Header Remote only", "Remote"), (jobs[2].Title, jobs[2].Location)); // sem "|": o cabeçalho todo vira o título
    }

    [Fact]
    public async Task HackerNews_reports_a_missing_hiring_thread()
    {
        var (t, _, sources) = Setup(h => h.On("GET", "search_by_date", """{"hits":[{"objectID":"700","title":"Ask HN: Who wants to be hired?"}]}"""));
        using var _ = t;
        var error = await Assert.ThrowsAsync<CollectorException>(() => Collect(sources.HackerNewsHiring));
        Assert.Contains("Who is hiring", error.Message);
    }
}
