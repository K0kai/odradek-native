using System.Text.Json.Nodes;
using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Ai;
using Odradek.Core.Candidate;
using Odradek.Core.Engines;
using Xunit;

namespace Odradek.Core.Tests;

public sealed class TailoredResumeServiceTests : IDisposable
{
    private readonly TempDb _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task GeneratesSavesEditsAndPurgesWithoutTouchingTheJobStatus()
    {
        var profiles = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "resume_profile_cases.json")))!;
        long id;
        using (var c = _temp.Db.Open())
        {
            c.Execute("INSERT INTO resumes(language,stored_path,file_sha256,extracted_text,profile_json,profile_version,created_at,updated_at) VALUES('pt','x','sha',@text,@profile,'2','x','x')",
                new { text = profiles["resume_pt"]!.GetValue<string>(), profile = profiles["profile_pt"]!.ToJsonString() });
            id = c.ExecuteScalar<long>(@"INSERT INTO jobs(source,title,company,location,description,url,first_seen_at,status,fingerprint,language)
                VALUES('test','Analista','Empresa','Remoto','Descrição','https://x.test/1','x','review','f','pt') RETURNING id");
        }
        var service = new TriageService(_temp.Db, new AiClient(new HttpClient(new FakeAiHandler()), null, null, new AiClientOptions()), _ => "TEST-KEY");
        CallJson fake = (_, _, _, _, _, _) => Task.FromResult((JsonObject)JsonNode.Parse("""{"roles":[],"skill_ids":[]}""")!);

        var created = await service.CreateTailoredResumeAsync(id, fake);
        Assert.Equal(created.Body, service.LoadTailoredResume(id)!.Body);
        service.SaveTailoredResume(id, "editado");
        Assert.Equal("editado", service.LoadTailoredResume(id)!.Body);
        await service.CreateTailoredResumeAsync(id, fake);
        Assert.Equal(created.Body, service.LoadTailoredResume(id)!.Body);
        using var check = _temp.Db.Open();
        Assert.Equal("review", check.ExecuteScalar<string>("SELECT status FROM jobs WHERE id=@id", new { id }));

        check.Execute("UPDATE jobs SET status='ignored', reviewed_at='x' WHERE id=@id", new { id });
        new JobActions(_temp.Db).PurgeIgnored();
        Assert.Null(service.LoadTailoredResume(id));
    }
}
