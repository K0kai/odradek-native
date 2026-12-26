using System.Text.Json.Nodes;
using Odradek.Core.Apply;

namespace Odradek.Core.Tests;

public class ApplyCaptchaUploadTests
{
    [Theory]
    // Vaga 2909 (Indeed): o currículo foi como "imagem de perfil".
    [InlineData("Enviar Imagem de Perfil Carregar um arquivo Os tipos de arquivo aceitos são PDF, DOCX, JPG, PNG", "resume", "")]
    [InlineData("Anexe seu certificado", "resume", "")]
    [InlineData("Documentos de apoio", "resume", "")]
    [InlineData("Documentos de apoio", "cover_letter", "cover_letter")]
    [InlineData("Supporting documents", "resume", "")]
    [InlineData("Carta de apresentação", "resume", "cover_letter")]
    [InlineData("Currículo (com foto)", "resume", "resume")]
    [InlineData("Carregar um arquivo Os tipos de arquivo aceitos são PDF, JPG, PNG", "resume", "resume")]
    public void Only_resume_and_cover_letter_are_attached(string label, string proposed, string expected) =>
        Assert.Equal(expected, ActionValidator.UploadSlot(label, proposed));

    // Vaga 2944 (Indeed): o botão fica desativado até o captcha ser resolvido.
    [Fact]
    public async Task A_send_button_locked_by_a_captcha_goes_to_the_captcha_handling()
    {
        var session = new FakeSession
        {
            Custom = _ => new PageSnapshot("https://smartapply.indeed.test/review", "Verificar", "Verificar sua candidatura",
                [new PageElement("f0e17", "button", "Enviar sua candidatura", Disabled: true)],
                ["https://www.recaptcha.net/recaptcha/enterprise/anchor?k=x&size=normal"]),
        };
        var calls = 0;
        Task<(JsonObject, string)> Submit(string prompt, JsonObject schema, CancellationToken ct) => Task.FromResult((new JsonObject
        {
            ["page_kind"] = "review", ["notes"] = "submit",
            ["actions"] = new JsonArray(new JsonObject { ["op"] = "submit", ["id"] = "f0e17", ["value"] = "", ["source"] = "" }),
        }, $"gemini/test{++calls}"));
        var log = new List<string>();
        var agent = new ApplyAgent(session, Submit, new ApplyAnswers((_, _) => Task.FromResult(("", "gemini/test")), []), [], new JsonObject(),
            new ApplyFiles(null, null), new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, log.Add, (_, _) => { }).ForRun(1);

        var outcome = await agent.RunAsync(new ApplyJob(1, 1, "Assistente", "Acme", "https://br.indeed.test/1", ""), default);

        Assert.Equal(ApplyStates.Manual, outcome.State);
        Assert.StartsWith("captcha", outcome.Detail);
        Assert.Equal(1, calls); // na primeira leitura, sem esperar a página "travar"
    }

    // O campo obrigatório pede foto e a IA só clica em continuar: vai para o usuário com o motivo, sem anexar o currículo.
    [Fact]
    public async Task A_required_photo_upload_ends_as_manual_with_the_reason()
    {
        var session = new FakeSession
        {
            Custom = _ => new PageSnapshot("https://jobs.acme.test/1/apply", "Apply", "",
                [new PageElement("f0e1", "file", "Foto de perfil", Required: true), new PageElement("f0e2", "button", "Continuar")], []),
        };
        static Task<(JsonObject, string)> Next(string prompt, JsonObject schema, CancellationToken ct) => Task.FromResult((new JsonObject
        {
            ["page_kind"] = "form", ["notes"] = "next",
            ["actions"] = new JsonArray(new JsonObject { ["op"] = "click", ["id"] = "f0e2", ["value"] = "", ["source"] = "" }),
        }, "gemini/test"));
        var agent = new ApplyAgent(session, Next, new ApplyAnswers((_, _) => Task.FromResult(("", "gemini/test")), []), [], new JsonObject(),
            new ApplyFiles("C:/x/cv.pdf", null), new ApplyAgentOptions { ActionPause = () => TimeSpan.Zero }, _ => { }, (_, _) => { }).ForRun(1);

        var outcome = await agent.RunAsync(new ApplyJob(1, 1, "Assistente", "Acme", "https://jobs.acme.test/1", ""), default);

        Assert.Equal(ApplyStates.Manual, outcome.State);
        Assert.Contains("Foto de perfil", outcome.Detail);
        Assert.DoesNotContain(session.Log, l => l.StartsWith("upload", StringComparison.Ordinal));
    }
}
