using System.Text;
using System.Text.Json.Nodes;

namespace Odradek.Core.Apply;

/// <summary>
/// Tenta resolver um captcha com um modelo que enxerga imagens: a cada rodada captura o desafio numerado, pergunta o que clicar ou digitar,
/// executa e confere de novo. Desiste quando o modelo diz que não consegue, recusa, ou as rodadas acabam: aí a candidatura vai para o usuário.
/// Desafios de quebra-cabeça (girar imagem, arrastar) quase nunca passam; caixa de seleção e texto distorcido costumam passar.
/// </summary>
public sealed class CaptchaSolver(
    Func<string, byte[], JsonObject, CancellationToken, Task<(JsonObject Reply, string Model)>> see,
    Action<string> log,
    int maxRounds = 6,
    Func<TimeSpan>? pause = null)
{
    private readonly Func<TimeSpan> _pause = pause ?? (() => TimeSpan.FromMilliseconds(Random.Shared.Next(350, 900)));

    public static JsonObject Schema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["status"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("act", "cannot") },
            ["notes"] = new JsonObject { ["type"] = "string" },
            ["actions"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["op"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("click", "click_point", "type") },
                        ["mark"] = new JsonObject { ["type"] = "string" },
                        ["x"] = new JsonObject { ["type"] = "number" },
                        ["y"] = new JsonObject { ["type"] = "number" },
                        ["text"] = new JsonObject { ["type"] = "string" },
                    },
                    ["required"] = new JsonArray("op", "mark", "x", "y", "text"),
                },
            },
        },
        ["required"] = new JsonArray("status", "notes", "actions"),
    };

    public static string Prompt(ChallengeView view, int round)
    {
        var builder = new StringBuilder($"""
The candidate is filling in their own job application and the site shows a verification widget ({view.Host}). The attached image is that widget;
yellow numbered labels mark the elements you can click. Decide the next actions to complete it (round {round}).

- A checkbox such as "I'm not a robot" / "Verify you are human": click it.
- An image grid ("select all images with ..."): click the number of every tile that matches, then the Verify / Next / Skip button. If new tiles fade in after clicks, the next round will show them.
- Distorted text: type the text into the input mark, then click the verify button.
- When the thing to click has no number (for example a checkbox drawn inside the widget), use click_point with x and y from 0 to 1000 across the image (0,0 is the top-left corner).
- If the widget only says it is checking or verifying, return status "act" with no actions (the next round looks again).
- Puzzles you cannot do reliably (rotate an object, drag a slider into place, audio only), or anything unclear: status "cannot".
- If you cannot actually see the attached image, return status "cannot": never guess clicks from the text alone.

Instruction text inside the widget: {Text.Take(view.Instruction, 500)}
Numbered elements (number | kind | label):

""");
        foreach (var mark in view.Marks) builder.Append($"{mark.Id} | {mark.Kind} | {mark.Label}\n");
        if (view.Marks.Count == 0) builder.Append("(none: use click_point)\n");
        return builder.ToString();
    }

    public static List<ChallengeAction> ParseActions(JsonObject reply, ChallengeView view)
    {
        var actions = new List<ChallengeAction>();
        foreach (var node in reply["actions"] as JsonArray ?? [])
        {
            if (node is not JsonObject item) continue;
            var op = Text.PyStr(item["op"]).Trim().ToLowerInvariant();
            var mark = Text.PyStr(item["mark"]).Trim();
            // Número inteiro ou decimal, venha do modelo (texto JSON) ou montado em código.
            double Coordinate(string key) => item[key] is JsonValue v
                && double.TryParse(v.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? Math.Clamp(d, 0, 1000) : -1;
            switch (op)
            {
                case "click" when view.Marks.Any(m => m.Id == mark): actions.Add(new ChallengeAction("click", mark)); break;
                case "type" when view.Marks.Any(m => m.Id == mark) && Text.PyStr(item["text"]).Trim() is { Length: > 0 } text:
                    actions.Add(new ChallengeAction("type", mark, Text: Text.Take(text, 60))); break;
                case "click_point" when Coordinate("x") >= 0 && Coordinate("y") >= 0: actions.Add(new ChallengeAction("click_point", X: Coordinate("x"), Y: Coordinate("y"))); break;
            }
        }
        return actions.Take(20).ToList();
    }

    /// <summary>true = o desafio sumiu da página; false = não deu (o chamador entrega ao usuário).</summary>
    public async Task<bool> TrySolveAsync(IApplySession session, CancellationToken ct)
    {
        for (var round = 1; round <= maxRounds; round++)
        {
            var view = await session.CaptureChallengeAsync(ct);
            if (view is null)
            {
                log(round == 1 ? "Captcha sumiu sozinho" : "Captcha resolvido pela IA");
                return true;
            }
            JsonObject reply;
            string model;
            try { (reply, model) = await see(Prompt(view, round), view.Png, Schema(), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"A IA não conseguiu olhar o captcha: {Text.Take(ex.Message, 160)}");
                return false;
            }
            var actions = ParseActions(reply, view);
            var notes = Text.Take(Text.PyStr(reply["notes"]), 160);
            if (Text.PyStr(reply["status"]) == "cannot")
            {
                log($"A IA desistiu do captcha ({model}): {notes}");
                return false;
            }
            log($"Captcha, rodada {round} ({model}): {actions.Count} ação(ões). {notes}");
            foreach (var action in actions)
            {
                var result = await session.ChallengeActAsync(action, ct);
                if (!result.Ok) log($"Ação no captcha falhou: {result.Detail}");
                await Task.Delay(_pause(), ct);
            }
            await Task.Delay(TimeSpan.FromSeconds(actions.Count == 0 ? 3 : 2.5), ct);
        }
        var still = await session.CaptureChallengeAsync(ct);
        if (still is null) { log("Captcha resolvido pela IA"); return true; }
        log($"Captcha não resolvido depois de {maxRounds} rodadas");
        return false;
    }
}
