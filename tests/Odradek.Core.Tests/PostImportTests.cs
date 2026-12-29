using Dapper;
using Odradek.Core.Actions;
using Odradek.Core.Apply;
using Odradek.Core.Collector;

namespace Odradek.Core.Tests;

public class PostImportTests
{
    private const string Post = "Olha a vaga!!\nDesenvolvedor Java\nCLIENTE: Acme\nHome office\nMe envie seu currículo por e-mail: rh@consultoria.test";
    private static readonly PostDraft Draft = new("Desenvolvedor Java", "Consultoria", "Home office", "pt");

    [Fact]
    public void Imported_post_waits_for_the_user_with_its_contact_and_no_browser_apply()
    {
        using var t = new TempDb();
        var (id, existing) = PostImport.Save(t.Db, Post, Draft);
        using var c = t.Db.Open();
        var row = c.QuerySingle<(string Status, string Language, string Url, string Description)>("SELECT status, language, url, description FROM jobs WHERE id=@id", new { id });
        Assert.False(existing);
        Assert.Equal("worth", row.Status);
        Assert.Equal("pt", row.Language);
        Assert.True(PostImport.IsPostUrl(row.Url));
        Assert.Equal(["rh@consultoria.test"], Emails.JobContacts(row.Description, row.Url, "Consultoria"));
        Assert.Null(new ApplyStore(t.Db).Enqueue(id));
        Assert.Equal(0, c.ExecuteScalar<long>("SELECT COUNT(*) FROM queue_jobs"));
    }

    [Fact]
    public void Same_post_opens_the_existing_job_and_a_different_one_is_new()
    {
        using var t = new TempDb();
        var first = PostImport.Save(t.Db, Post, Draft).Id;
        Assert.Equal((first, true), PostImport.Save(t.Db, Post, Draft));
        var other = PostImport.Save(t.Db, Post.Replace("Java", "Kotlin"), Draft with { Title = "Desenvolvedor Kotlin" });
        Assert.False(other.Existing);
        Assert.NotEqual(first, other.Id);
    }

    [Fact]
    public void Title_and_text_are_required()
    {
        using var t = new TempDb();
        Assert.Throws<ActionException>(() => PostImport.Save(t.Db, Post, Draft with { Title = " " }));
        Assert.Throws<ActionException>(() => PostImport.Save(t.Db, " ", Draft));
    }

    [Theory]
    [InlineData("Ana Júlia de Souza", "pt", "Curriculo_Ana_Julia_de_Souza.pdf")]
    [InlineData("Ana", "en", "Resume_Ana.pdf")]
    [InlineData("", "pt", "Curriculo.pdf")]
    public void Attachment_has_a_readable_name(string candidate, string language, string expected) =>
        Assert.Equal(expected, EmailActions.AttachmentName(candidate, language));
}
