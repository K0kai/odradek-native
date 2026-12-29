using Dapper;
using Odradek.Core.Ai;
using Odradek.Core.Collector;
using Odradek.Core.Engines;

namespace Odradek.Core.Tests;

public class PostImportLetterTests
{
    [Fact]
    public async Task Letter_follows_the_language_confirmed_for_the_post()
    {
        using var t = new TempDb();
        var text = string.Join('\n', Enumerable.Repeat("Java Spring Boot Kafka Docker Kubernetes AWS PostgreSQL Redis Git Jenkins", 8)) + "\nrh@consultoria.test";
        Assert.True(LanguageDetector.IsOther("Java Developer\n" + text)); // sem a escolha do usuário, a carta sairia em inglês
        var id = PostImport.Save(t.Db, text, new PostDraft("Java Developer", "Consultoria", "", "pt")).Id;
        var handler = new FakeAiHandler().Gemini("Prezados, segue minha candidatura.");
        var options = new AiClientOptions { FallbackModels = [], RetryDelays = [], Pause = (_, _) => Task.CompletedTask };
        await new TriageService(t.Db, new AiClient(new HttpClient(handler), null, null, options), _ => "TEST-KEY").CreateCoverLetterAsync(id);
        using var c = t.Db.Open();
        Assert.Equal("pt", c.ExecuteScalar<string>("SELECT language FROM cover_letters WHERE job_id=@id", new { id }));
    }
}
