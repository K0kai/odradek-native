using System.Text.RegularExpressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Odradek.Core.Apply;

namespace Odradek.Apply;

/// <summary>
/// Abre o Edge/Chrome instalado (nada é baixado) com um perfil só das candidaturas, numa janela minimizada: não atrapalha como um navegador sem
/// interface, mas os sites o tratam como um navegador comum. Um clique no ícone da barra de tarefas mostra a página; ela só vem sozinha para
/// a tela num captcha.
/// </summary>
public sealed class PlaywrightApplyBrowser : IApplyBrowserFactory
{
    public async Task<IApplySession> OpenAsync(ApplyBrowserOptions options, CancellationToken ct)
    {
        Directory.CreateDirectory(options.ProfileDir);
        var playwright = await Playwright.CreateAsync();
        try
        {
            var launch = new BrowserTypeLaunchPersistentContextOptions
            {
                Headless = options.Headless && !options.Visible,
                ViewportSize = ViewportSize.NoViewport,
                IgnoreDefaultArgs = ["--enable-automation"],
                Args = options.Headless && !options.Visible
                    ? ["--disable-blink-features=AutomationControlled", "--window-size=1366,900"]
                    : ["--disable-blink-features=AutomationControlled", "--window-position=80,40", "--window-size=1366,900", "--no-first-run", "--no-default-browser-check",
                       // Minimizada, a página segue desenhando e com os temporizadores no ritmo normal.
                       "--disable-backgrounding-occluded-windows", "--disable-renderer-backgrounding", "--disable-background-timer-throttling"],
                AcceptDownloads = false,
                Timeout = 60_000,
            };
            if (options.ExecutablePath is { Length: > 0 } path && File.Exists(path)) launch.ExecutablePath = path;
            else launch.Channel = "msedge"; // sempre presente no Windows 11
            var context = await playwright.Chromium.LaunchPersistentContextAsync(options.ProfileDir, launch);
            var page = context.Pages.Count > 0 ? context.Pages[0] : await context.NewPageAsync();
            var session = new PlaywrightApplySession(playwright, context, page, options.Headless);
            // A janela fica minimizada na barra de tarefas: um clique no ícone mostra a página a qualquer momento.
            if (options.Visible) session.Shown = true;
            else await session.ShowWindowAsync(false, ct);
            return session;
        }
        catch
        {
            playwright.Dispose();
            throw;
        }
    }
}

internal sealed class PlaywrightApplySession : IApplySession
{
    private const int MinFrameWidth = 200, MinFrameHeight = 100, MinChallengeSize = 30;

    private static readonly string SnapshotScript = Resource("snapshot.js");

    private readonly IPlaywright _playwright;
    private readonly IBrowserContext _context;
    private IPage _page;
    private readonly Dictionary<int, IFrame> _frames = [];

    private readonly bool _headless;

    public PlaywrightApplySession(IPlaywright playwright, IBrowserContext context, IPage page, bool headless)
    {
        _headless = headless;
        _playwright = playwright;
        _context = context;
        _page = page;
        // "Candidatar-se no site da empresa" costuma abrir outra aba: o agente segue a mais nova e, se ela fechar (janela de login
        // do Google, aba que se fecha sozinha), volta para a anterior que continua aberta.
        _context.Page += (_, opened) =>
        {
            _page = opened;
            _ = KeepMinimizedAsync(opened);
            opened.Close += (_, closed) =>
            {
                if (ReferenceEquals(_page, closed) && _context.Pages.LastOrDefault(p => !p.IsClosed) is { } previous) _page = previous;
            };
        };
        _context.Close += (_, _) => _closed.TrySetResult();
    }

    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A janela está na tela de propósito (login feito por você, captcha): abas novas não a escondem.</summary>
    internal bool Shown { get; set; }

    /// <summary>
    /// Uma aba ou janela nova ("Candidatar-se no site da empresa") traz o navegador para a frente, por cima do que você está fazendo: volta
    /// a minimizar. Mais de uma vez, porque a restauração às vezes chega depois do aviso de aba nova.
    /// </summary>
    private async Task KeepMinimizedAsync(IPage opened)
    {
        foreach (var wait in (int[])[0, 300, 1200])
        {
            await Task.Delay(wait);
            if (_headless || Shown || opened.IsClosed) return;
            try { await SetWindowAsync(opened, false); }
            catch (PlaywrightException) { /* a aba fechou no meio */ }
        }
    }

    private async Task SetWindowAsync(IPage page, bool visible)
    {
        var cdp = await _context.NewCDPSessionAsync(page);
        var window = await cdp.SendAsync("Browser.getWindowForTarget");
        var id = window?.GetProperty("windowId").GetInt32() ?? 0;
        Task Bounds(Dictionary<string, object> bounds) => cdp.SendAsync("Browser.setWindowBounds", new Dictionary<string, object> { ["windowId"] = id, ["bounds"] = bounds });
        // O estado vai numa chamada e a posição noutra: o navegador recusa mover uma janela minimizada.
        await Bounds(new() { ["windowState"] = visible ? "normal" : "minimized" });
        if (visible) await Bounds(new() { ["left"] = 80, ["top"] = 40, ["width"] = 1366, ["height"] = 900 });
        await cdp.DetachAsync();
    }

    private static readonly string ChallengeScript = Resource("challenge.js");

    // O que o próprio site lê para saber que o captcha passou: o token preenchido (reCAPTCHA, hCaptcha, Turnstile) ou a caixa do reCAPTCHA marcada.
    private const string SolvedScript = """
        () => {
          // O reCAPTCHA invisível (o selo) preenche o próprio token sozinho: não diz nada sobre a caixa "Não sou um robô" da página.
          const silent = (el) => el.name === "g-recaptcha-response"
            && (!!el.closest(".grecaptcha-badge") || !!el.parentElement?.querySelector('iframe[src*="size=invisible"]'));
          const filled = (selector) => [...document.querySelectorAll(selector)].some((el) => !silent(el) && String(el.value || "").length > 20);
          return filled('textarea[name="g-recaptcha-response"]') || filled('textarea[name="h-captcha-response"]')
            || filled('input[name="cf-turnstile-response"]') || filled('[name$="-captcha-response"]')
            || document.querySelector('#recaptcha-anchor[aria-checked="true"]') !== null;
        }
        """;

    /// <summary>Algum quadro da página tem o captcha resolvido.</summary>
    private async Task<bool> ChallengeSolvedAsync()
    {
        foreach (var frame in _page.Frames)
        {
            if (frame.IsDetached) continue;
            try { if (await frame.EvaluateAsync<bool>(SolvedScript)) return true; }
            catch (PlaywrightException) { }
        }
        return false;
    }
    private (IFrame Frame, IElementHandle Element)? _challenge;

    public async Task<ChallengeView?> CaptureChallengeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        (IFrame Frame, IElementHandle Element, float Area)? best = null;
        foreach (var frame in _page.Frames)
        {
            if (frame == _page.MainFrame || frame.IsDetached || !PageDetectors.IsChallengeFrame(frame.Url)) continue;
            try
            {
                var element = await frame.FrameElementAsync();
                var box = await element.BoundingBoxAsync();
                if (box is null || box.Width < MinChallengeSize || box.Height < MinChallengeSize || !await element.IsVisibleAsync()) continue;
                var area = box.Width * box.Height;
                if (best is null || area > best.Value.Area) best = (frame, element, area); // o reCAPTCHA de imagens (bframe) é maior que a caixa
            }
            catch (PlaywrightException) { }
        }
        if (best is not { } chosen || await ChallengeSolvedAsync()) { _challenge = null; return null; }
        _challenge = (chosen.Frame, chosen.Element);
        var marks = new List<ChallengeMark>();
        var instruction = "";
        try
        {
            await chosen.Frame.EvaluateAsync(ChallengeScript);
            if (JsonNode.Parse(await chosen.Frame.EvaluateAsync<string>("() => JSON.stringify(window.__odrChallenge.mark())")) is JsonObject data)
            {
                instruction = Str(data["instruction"]);
                foreach (var node in data["marks"] as JsonArray ?? [])
                    if (node is JsonObject m) marks.Add(new ChallengeMark(Str(m["id"]), Str(m["kind"]), Str(m["label"])));
            }
        }
        catch (PlaywrightException) { /* widget fechado (Turnstile): sem marcas, a IA clica por coordenada */ }
        byte[] png;
        try { png = await chosen.Element.ScreenshotAsync(new ElementHandleScreenshotOptions { Timeout = 10_000 }); }
        finally
        {
            try { await chosen.Frame.EvaluateAsync("() => window.__odrChallenge && window.__odrChallenge.unmark()"); } catch (PlaywrightException) { }
        }
        return new ChallengeView(PageDetectors.HostOf(chosen.Frame.Url), instruction, png, marks);
    }

    public async Task<ActionOutcome> ChallengeActAsync(ChallengeAction action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_challenge is not { } challenge) return new ActionOutcome(false, "nenhum captcha capturado");
        try
        {
            var box = await challenge.Element.BoundingBoxAsync();
            if (box is null) return new ActionOutcome(false, "o captcha sumiu");
            switch (action.Op)
            {
                case "click_point":
                    await HumanClickAsync(box.X + (float)(action.X / 1000 * box.Width), box.Y + (float)(action.Y / 1000 * box.Height), ct);
                    break;
                case "click":
                case "type":
                    var target = challenge.Frame.Locator($"[data-odr-mark=\"{action.Mark}\"]").First;
                    var inner = await target.BoundingBoxAsync(new LocatorBoundingBoxOptions { Timeout = 5000 });
                    if (inner is null) return new ActionOutcome(false, $"marca {action.Mark} sumiu");
                    await HumanClickAsync(inner.X + inner.Width / 2, inner.Y + inner.Height / 2, ct);
                    if (action.Op == "type") await target.PressSequentiallyAsync(action.Text, new LocatorPressSequentiallyOptions { Delay = Random.Shared.Next(60, 140) });
                    break;
                default:
                    return new ActionOutcome(false, $"ação desconhecida {action.Op}");
            }
            return new ActionOutcome(true);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return new ActionOutcome(false, Odradek.Core.Text.Take(ex.Message.Split('\n')[0], 200));
        }
    }

    /// <summary>Clique com o mouse indo até o ponto (coordenadas da página), não um clique sintético.</summary>
    private async Task HumanClickAsync(float x, float y, CancellationToken ct)
    {
        await _page.Mouse.MoveAsync(x + Random.Shared.Next(-3, 4), y + Random.Shared.Next(-3, 4), new MouseMoveOptions { Steps = Random.Shared.Next(8, 18) });
        await Task.Delay(Random.Shared.Next(80, 220), ct);
        await _page.Mouse.ClickAsync(x, y, new MouseClickOptions { Delay = Random.Shared.Next(40, 120) });
    }

    public async Task<IReadOnlyList<string>> CookieNamesAsync(string domain, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cookies = await _context.CookiesAsync();
        return cookies.Where(c => ApplyRuntime.DomainMatches(c.Domain, domain)).Select(c => c.Name).Distinct().ToList();
    }

    public async Task WaitForCloseAsync(TimeSpan max, CancellationToken ct)
    {
        // A janela pode ser fechada pelo X (fecha o contexto) ou ficar só sem abas.
        var until = DateTime.UtcNow + max;
        // Fechada a janela não há mais o que ler: o login feito nela é guardado enquanto ela está aberta.
        while (DateTime.UtcNow < until && !_closed.Task.IsCompleted && _context.Pages.Any(p => !p.IsClosed))
        {
            await KeepSessionsAsync();
            await Task.WhenAny(_closed.Task, Task.Delay(1000, ct));
        }
        ct.ThrowIfCancellationRequested();
    }

    public string CurrentUrl => _page.Url;

    private static string Resource(string name)
    {
        using var stream = typeof(PlaywrightApplySession).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"Recurso {name} ausente");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public async Task GotoAsync(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_page.IsClosed) _page = _context.Pages.LastOrDefault(p => !p.IsClosed) ?? await _context.NewPageAsync();
        await _page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60_000 });
    }

    public async Task SettleAsync(TimeSpan max, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { await _page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new PageWaitForLoadStateOptions { Timeout = (float)max.TotalMilliseconds }); } catch (TimeoutException) { }
        try { await _page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = (float)Math.Min(max.TotalMilliseconds, 5000) }); } catch (TimeoutException) { }
        await Task.Delay(600, ct); // formulários montados por script depois do carregamento
    }

    /// <summary>Quadros que contam: o principal e os embutidos grandes o bastante para um formulário (ou para um desafio, quando <paramref name="minWidth"/> é pequeno).</summary>
    private async Task<List<(int Index, IFrame Frame)>> FramesAsync(int minWidth, int minHeight)
    {
        var list = new List<(int, IFrame)>();
        var index = 0;
        foreach (var frame in _page.Frames)
        {
            var current = index++;
            if (frame == _page.MainFrame) { list.Add((current, frame)); continue; }
            if (frame.IsDetached) continue;
            try
            {
                var element = await frame.FrameElementAsync();
                var box = await element.BoundingBoxAsync();
                if (box is not null && box.Width >= minWidth && box.Height >= minHeight && await element.IsVisibleAsync()) list.Add((current, frame));
            }
            catch (PlaywrightException) { /* quadro sumiu no meio do caminho */ }
        }
        return list;
    }

    public async Task<PageSnapshot> SnapshotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_page.IsClosed) _page = _context.Pages.LastOrDefault(p => !p.IsClosed) ?? await _context.NewPageAsync();
        _frames.Clear();
        _read.Clear();
        var elements = new List<PageElement>();
        var text = "";
        var title = "";
        var overlay = "";
        var hasPassword = false;
        foreach (var (index, frame) in await FramesAsync(MinFrameWidth, MinFrameHeight))
        {
            JsonObject? data;
            try
            {
                await frame.EvaluateAsync(SnapshotScript);
                var json = await frame.EvaluateAsync<string>("(f) => JSON.stringify(window.__odr.snapshot(f))", index);
                data = JsonNode.Parse(json) as JsonObject;
            }
            catch (PlaywrightException) { continue; }
            if (data is null) continue;
            _frames[index] = frame;
            _read[index] = (frame.Url, new JsonArray((data["elements"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(e => (JsonNode?)new JsonObject { ["id"] = Str(e["id"]), ["kind"] = Str(e["kind"]), ["label"] = Str(e["label"]) }).ToArray()).ToJsonString());
            if (frame == _page.MainFrame) { title = Str(data["title"]); text = Str(data["text"]); overlay = Str(data["overlay"]); }
            else if (Str(data["text"]) is { Length: > 0 } inner) text += $"\n[embedded form {new Uri(frame.Url).Host}]\n{Odradek.Core.Text.Take(inner, 2500)}";
            hasPassword |= data["hasPassword"] is JsonValue p && p.GetValue<bool>();
            foreach (var node in data["elements"] as JsonArray ?? [])
            {
                if (node is not JsonObject e) continue;
                elements.Add(new PageElement(
                    Str(e["id"]), Str(e["kind"]), Str(e["label"]), Str(e["type"]), Bool(e["required"]), ActionValidator.WithoutPlaceholder(Str(e["kind"]), Str(e["value"])),
                    (e["options"] as JsonArray)?.Select(o => Str(o)).Where(o => o.Length > 0).ToList(), ActionValidator.RealError(Str(e["error"]), Str(e["value"])), Bool(e["checked"]), Bool(e["disabled"]),
                    Bool(e["covered"]), Str(e["placeholder"]), Str(e["prefix"]), Int(e["maxLength"])));
            }
        }
        var challengeFrames = (await FramesAsync(MinChallengeSize, MinChallengeSize)).Select(f => f.Frame.Url).ToList();
        var solved = challengeFrames.Any(PageDetectors.IsChallengeFrame) && await ChallengeSolvedAsync();
        return new PageSnapshot(_page.Url, title, text, elements, challengeFrames, hasPassword, solved, overlay);
    }

    private static string Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToString() ?? "";
    private static bool Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static int Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;

    /// <summary>Os campos da última leitura de cada quadro, para <see cref="RebindAsync"/>.</summary>
    private readonly Dictionary<int, (string Url, string Fields)> _read = [];

    /// <summary>
    /// O site pode remontar o formulário entre a leitura e a ação: o id some junto com o elemento antigo, a lista saía sem opções e o
    /// preenchimento esperava até estourar o tempo (Indeed, vaga 2959). Na mesma página, os ids voltam para os elementos novos.
    /// </summary>
    private async Task RebindAsync(string id)
    {
        if (Locate(id) is not { } target) return;
        var index = _frames.First(kv => kv.Value == target.Frame).Key;
        if (!_read.TryGetValue(index, out var read) || Origin(target.Frame.Url) != Origin(read.Url)) return;
        try
        {
            if (await target.Locator.CountAsync() > 0) return;
            await target.Frame.EvaluateAsync(SnapshotScript); // a página pode ter recarregado
            await target.Frame.EvaluateAsync("([f, known]) => window.__odr.rebind(f, JSON.parse(known))", new object[] { index, read.Fields });
        }
        catch (PlaywrightException) { /* o quadro saiu da página: a ação falha e a próxima leitura vale */ }
    }

    private static string Origin(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : url;

    public async Task<bool> PresentAsync(string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await RebindAsync(id);
        if (Locate(id) is not { } target) return true; // sem quadro conhecido não há o que conferir
        try { return await target.Locator.CountAsync() > 0; }
        catch (PlaywrightException) { return false; }
    }

    private (IFrame Frame, ILocator Locator)? Locate(string id)
    {
        var match = System.Text.RegularExpressions.Regex.Match(id, @"^f(\d+)e\d+$");
        if (!match.Success || !_frames.TryGetValue(int.Parse(match.Groups[1].Value), out var frame)) return null;
        return (frame, frame.Locator($"[data-odr-id=\"{id}\"]").First);
    }

    public async Task<ActionOutcome> ExecuteAsync(ApplyAction action, ApplyFiles files, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (action.Op == "wait") { await Task.Delay(2000, ct); return new ActionOutcome(true); }
        await RebindAsync(action.Id);
        if (Locate(action.Id) is not { } target) return new ActionOutcome(false, "elemento não encontrado");
        // Sem isto o preenchimento esperava o elemento sumido até estourar o tempo.
        if (action.Op is "fill" or "choose" or "check" or "uncheck" or "upload" && !await PresentAsync(action.Id, ct))
            return new ActionOutcome(false, "o campo sumiu da página (o site remontou o formulário)");
        var (frame, locator) = target;
        try
        {
            switch (action.Op)
            {
                case "fill":
                    await locator.ScrollIntoViewIfNeededAsync(new LocatorScrollIntoViewIfNeededOptions { Timeout = 5000 });
                    await locator.FillAsync(action.Value, new LocatorFillOptions { Timeout = 10_000 });
                    // Desfocar de verdade: só assim o navegador dispara "change". Com um "blur" sintético o site não revalida e o erro
                    // de campo obrigatório continua na tela com o campo já preenchido (Contact Form 7).
                    await locator.BlurAsync(new LocatorBlurOptions { Timeout = 5000 });
                    break;
                case "choose":
                    await ChooseAsync(frame, locator, action, ct);
                    break;
                case "check":
                case "uncheck":
                    try { await locator.SetCheckedAsync(action.Op == "check", new LocatorSetCheckedOptions { Timeout = 6000 }); }
                    catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                    {
                        // Caixa desenhada por CSS (a de verdade fica escondida ou coberta): clica o próprio controle por script, sem esperar o mouse
                        // chegar, e só se o estado ainda não é o pedido.
                        var want = action.Op == "check";
                        await locator.EvaluateAsync("(el, want) => { if (el.checked !== want) el.click(); }", want, new LocatorEvaluateOptions { Timeout = 4000 });
                        if (await locator.IsCheckedAsync(new LocatorIsCheckedOptions { Timeout = 4000 }) != want) throw;
                    }
                    break;
                case "upload":
                    var file = action.Value == "cover_letter" ? files.CoverLetterPath : files.ResumePath;
                    if (file is null || !File.Exists(file)) return new ActionOutcome(false, action.Value == "cover_letter" ? "sem carta para anexar" : "sem currículo cadastrado");
                    await locator.SetInputFilesAsync(file, new LocatorSetInputFilesOptions { Timeout = 10_000 });
                    break;
                case "click":
                case "submit":
                    await locator.ScrollIntoViewIfNeededAsync(new LocatorScrollIntoViewIfNeededOptions { Timeout = 5000 });
                    try { await locator.ClickAsync(new LocatorClickOptions { Timeout = 8000 }); }
                    catch (TimeoutException) { await locator.EvaluateAsync("(el) => el.click()"); }
                    break;
                default:
                    return new ActionOutcome(false, $"ação desconhecida {action.Op}");
            }
            return new ActionOutcome(true);
        }
        catch (ListChoiceException ex)
        {
            return new ActionOutcome(false, ex.Message, ex.Offered, ex.Html);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return new ActionOutcome(false, Odradek.Core.Text.Take(ex.Message.Split('\n')[0], 200));
        }
    }

    /// <summary>A lista não tem a opção pedida: leva o que ela mostrou e a página com ela aberta.</summary>
    private sealed class ListChoiceException(string message, IReadOnlyList<string>? offered, string html) : Exception(message)
    {
        public IReadOnlyList<string>? Offered { get; } = offered;
        public string Html { get; } = html;
    }

    private static ListChoiceException NotListed(string value, IReadOnlyList<string> shown, bool complete, string html)
    {
        var list = shown.Count == 0 ? "nenhuma opção lida" : "opções lidas: " + Odradek.Core.Text.Take(string.Join(" | ", shown), 300);
        // Faixas de valor vão sempre para a pergunta: sem vê-las, você não tem como responder numa que exista.
        var ranges = shown.Count(o => o.Contains(" - ", StringComparison.Ordinal) && o.Any(char.IsAsciiDigit)) > shown.Count / 2;
        return new ListChoiceException($"opção \"{value}\" não está na lista ({list})", (complete || ranges) && shown.Count > 0 ? shown : null, html);
    }

    private async Task ChooseAsync(IFrame frame, ILocator locator, ApplyAction action, CancellationToken ct)
    {
        var tag = await locator.EvaluateAsync<string>("(el) => el.dataset.odrGroup ? 'group|radio' : el.tagName.toLowerCase() + '|' + (el.getAttribute('type') || el.getAttribute('role') || '')");
        if (tag.StartsWith("select|", StringComparison.Ordinal))
        {
            var labels = await locator.EvaluateAsync<string[]>("(el) => [...el.options].map((o) => o.text.replace(/\\s+/g, ' ').trim())");
            var label = ActionValidator.PickOption(labels, action.Value) ?? throw NotListed(action.Value, labels, true, "");
            await locator.SelectOptionAsync(new SelectOptionValue { Label = label }, new LocatorSelectOptionOptions { Timeout = 8000 });
            return;
        }
        if (tag.EndsWith("|radio", StringComparison.Ordinal))
        {
            var radioId = "";
            foreach (var wanted in ActionValidator.Aliases(action.Value))
                if ((radioId = await frame.EvaluateAsync<string>("([id, wanted]) => window.__odr.radioFor(id, wanted)", new object[] { action.Id, wanted })).Length > 0) break;
            if (radioId.Length == 0) throw new PlaywrightException($"opção \"{action.Value}\" não encontrada");
            var radio = frame.Locator($"[data-odr-id=\"{radioId}\"]").First;
            try { await radio.ClickAsync(new LocatorClickOptions { Timeout = 6000 }); }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
                // Botão de rádio desenhado por CSS, com outro elemento por cima: o clique por script chega nele do mesmo jeito.
                await radio.EvaluateAsync("(el) => el.click()", null, new LocatorEvaluateOptions { Timeout = 4000 });
            }
            return;
        }
        if (await ReadMultiAsync(frame, locator, action.Id, ct) is { Count: > 0 } several)
        {
            await ChooseSeveralAsync(frame, locator, action, several, ct);
            return;
        }
        await ChooseFromListAsync(frame, locator, action, tag.StartsWith("input|", StringComparison.Ordinal), ct);
    }

    /// <summary>Os itens de uma lista de múltipla escolha; abre a lista se o site só a desenha aberta.</summary>
    private async Task<List<(string Id, string Label, bool Checked)>> ReadMultiAsync(IFrame frame, ILocator locator, string id, CancellationToken ct)
    {
        var items = await MultiItemsAsync(frame, id);
        if (items.Count > 0 || await locator.GetAttributeAsync("aria-haspopup", new LocatorGetAttributeOptions { Timeout = 4000 }) != "dialog") return items;
        // A lista já está no HTML e não é de múltipla escolha (vaga 2760): não se abre nada.
        if ((await OwnedOptionsAsync(frame, id)).Count > 0) return items;
        await OpenListAsync(locator);
        await Task.Delay(500, ct);
        items = await MultiItemsAsync(frame, id);
        await CloseListAsync(frame, locator, id);
        return items;
    }

    private async Task<List<(string Id, string Label, bool Checked)>> MultiItemsAsync(IFrame frame, string id)
    {
        var frameIndex = _frames.First(kv => kv.Value == frame).Key;
        var json = await frame.EvaluateAsync<string>("([f, id]) => JSON.stringify(window.__odr.multiOptions(f, id))", new object[] { frameIndex, id });
        return (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>().Select(o => (Str(o["id"]), Str(o["label"]), o["checked"]?.GetValue<bool>() == true)).ToList();
    }

    /// <summary>Marca as opções pedidas (e desmarca as outras); só vale se a lista passar a mostrar exatamente elas.</summary>
    private async Task ChooseSeveralAsync(IFrame frame, ILocator locator, ApplyAction action, List<(string Id, string Label, bool Checked)> items, CancellationToken ct)
    {
        var labels = items.Select(o => o.Label).ToList();
        var wanted = CheckboxGroups.Picked(labels, action.Value);
        if (wanted.Count == 0) throw NotListed(action.Value, labels, true, await PageHtmlAsync(ct));
        await locator.PressAsync("Enter", new LocatorPressOptions { Timeout = 4000 });
        await Task.Delay(500, ct);
        if (!await frame.EvaluateAsync<bool>("(id) => window.__odr.isOpen(id)", action.Id)) await OpenListAsync(locator);
        foreach (var item in await MultiItemsAsync(frame, action.Id))
        {
            var want = wanted.Contains(item.Label);
            if (want == item.Checked) continue;
            var option = frame.Locator($"[data-odr-id=\"{item.Id}\"]").First;
            await option.EvaluateAsync("(el) => el.click()", null, new LocatorEvaluateOptions { Timeout = 4000 });
            await Task.Delay(250, ct);
            // Lista que ignora o clique por script: o teclado marca o item com o foco.
            if (await option.GetAttributeAsync("aria-checked") == "true" != want)
            {
                await option.PressAsync("Space", new LocatorPressOptions { Timeout = 4000 });
                await Task.Delay(250, ct);
            }
        }
        var after = await MultiItemsAsync(frame, action.Id);
        await CloseListAsync(frame, locator, action.Id);
        // Lista que sumiu não prova nada: só vale lida de novo, com exatamente as pedidas marcadas.
        if (after.Count == 0 || after.Any(o => wanted.Contains(o.Label) != o.Checked))
            throw new PlaywrightException($"a lista não marcou: {string.Join(CheckboxGroups.Separator, wanted)}");
        await locator.EvaluateAsync("(el, label) => { el.dataset.odrChosen = label; }", string.Join(CheckboxGroups.Separator, wanted), new LocatorEvaluateOptions { Timeout = 2000 });
    }

    public async Task<IReadOnlyList<string>> MultiOptionsAsync(string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await RebindAsync(id);
        if (Locate(id) is not { } target) return [];
        try { return (await ReadMultiAsync(target.Item1, target.Item2, id, ct)).Select(o => o.Label).Distinct().ToList(); }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { return []; }
    }

    /// <summary>
    /// Lista personalizada (react-select, Workday, Gupy...): abre, digita cada grafia do valor e clica na opção que corresponde. Sem
    /// opção correspondente é falha (nada de Enter às cegas), e o que foi digitado sai do campo para não passar por preenchido.
    /// </summary>
    private async Task ChooseFromListAsync(IFrame frame, ILocator locator, ApplyAction action, bool typeable, CancellationToken ct)
    {
        if (await locator.GetAttributeAsync("data-uxi-widget-type", new LocatorGetAttributeOptions { Timeout = 4000 }) == "selectinput")
        {
            await ChoosePromptAsync(frame, locator, action, ct);
            return;
        }
        await OpenListAsync(locator);
        var offered = false;
        // Campo que não aceita texto, mas cuja lista abre com uma busca própria: digita nela.
        var search = typeable ? locator : await ListSearchAsync(frame, action.Id, ct);
        if (search is not null)
            foreach (var wanted in ActionValidator.Aliases(action.Value))
            {
                await search.FillAsync(wanted, new LocatorFillOptions { Timeout = 6000 });
                await Task.Delay(900, ct);
                var filtered = await OpenOptionsAsync(frame, action.Id);
                offered |= filtered.Count > 0;
                if (await ClickOptionAsync(frame, locator, filtered, wanted)) return;
            }
        // A busca do site não achou pelo texto (ou o campo não aceita texto): olha a lista inteira.
        if (search is not null) await search.FillAsync("", new LocatorFillOptions { Timeout = 6000 });
        await Task.Delay(700, ct);
        var all = await OpenOptionsAsync(frame, action.Id);
        offered |= all.Count > 0;
        if (await ClickOptionAsync(frame, locator, all, action.Value)) return;
        if (ActionValidator.RangeHolding(all.Select(o => o.Label).ToList(), action.Value) is { } range && await ClickOptionAsync(frame, locator, all, range)) return;
        // A lista não abriu para o clique, mas o campo declara qual é a sua e as opções estão lá.
        var owned = all.Count == 0 ? await OwnedOptionsAsync(frame, action.Id) : [];
        if (owned.Count > 0)
        {
            if (await ChooseOwnedAsync(frame, locator, action, owned, ct)) return;
            all = owned;
        }
        var html = await PageHtmlAsync(ct); // antes de fechar: é a lista aberta que mostra por que a opção não foi achada
        // Campo de busca que não mostra lista nenhuma (valor livre): vale só se o site guardar o texto depois do Enter e de sair do campo.
        if (typeable && !offered)
        {
            await locator.FillAsync(action.Value, new LocatorFillOptions { Timeout = 6000 });
            await locator.PressAsync("Enter");
            await CloseListAsync(frame, locator, action.Id);
            if ((await frame.EvaluateAsync<string>("(id) => window.__odr.chosen(id)", action.Id)).Length > 0) return;
        }
        if (typeable) await locator.FillAsync("", new LocatorFillOptions { Timeout = 6000 });
        await CloseListAsync(frame, locator, action.Id);
        // Lista com busca desenha só o começo (10 cidades de 5 570): a partir desse tamanho o que se leu não é a lista inteira.
        throw NotListed(action.Value, all.Select(o => o.Label).Distinct().ToList(), search is null || all.Count < 10, html);
    }

    /// <summary>
    /// Campo de busca com etiquetas (Workday): a busca só roda com Enter, a lista pode ter categorias, e só vale o que virou etiqueta.
    /// </summary>
    private async Task ChoosePromptAsync(IFrame frame, ILocator locator, ApplyAction action, CancellationToken ct)
    {
        async Task<bool> Picked()
        {
            await Task.Delay(600, ct);
            var chosen = await frame.EvaluateAsync<string>("(id) => window.__odr.chosen(id)", action.Id);
            return chosen.Length > 0 && ActionValidator.Aliases(action.Value).Any(wanted => ActionValidator.PickOption([chosen], wanted) is not null);
        }

        await OpenListAsync(locator);
        List<(string Id, string Label)> shown = [];
        foreach (var wanted in ActionValidator.Aliases(action.Value))
        {
            await locator.FillAsync(wanted, new LocatorFillOptions { Timeout = 6000 });
            await locator.PressAsync("Enter", new LocatorPressOptions { Timeout = 4000 });
            if (await Picked()) return; // resultado único: o site marca sozinho
            shown = await OpenOptionsAsync(frame, action.Id);
            // Um clique numa categoria não marca nada, só troca a lista: a opção é procurada de novo nela.
            for (var level = 0; level < 2 && await ClickOptionAsync(frame, locator, shown, wanted); level++)
            {
                if (await Picked()) return;
                shown = await OpenOptionsAsync(frame, action.Id);
            }
        }
        await locator.FillAsync("", new LocatorFillOptions { Timeout = 6000 });
        await locator.PressAsync("Enter", new LocatorPressOptions { Timeout = 4000 });
        await Task.Delay(700, ct);
        shown = await OpenOptionsAsync(frame, action.Id);
        // Rede social fica dentro de uma categoria: só as que dizem ser de rede social são abertas (clicar numa opção qualquer a marcaria).
        if (action.Value.Equals("LinkedIn", StringComparison.OrdinalIgnoreCase)
            && shown.FirstOrDefault(o => Regex.IsMatch(o.Label, @"rede|social|m[íi]dia|media", RegexOptions.IgnoreCase)) is { Id.Length: > 0 } category)
        {
            await frame.Locator($"[data-odr-id=\"{category.Id}\"]").First.ClickAsync(new LocatorClickOptions { Timeout = 6000 });
            await Task.Delay(700, ct);
            var inside = await OpenOptionsAsync(frame, action.Id);
            if (await ClickOptionAsync(frame, locator, inside, action.Value) && await Picked()) return;
            shown = [.. shown, .. inside];
        }
        var html = await PageHtmlAsync(ct);
        await CloseListAsync(frame, locator, action.Id);
        throw NotListed(action.Value, shown.Select(o => o.Label).Distinct().ToList(), false, html);
    }

    /// <summary>
    /// Abre a lista. No react-select o <input> fica debaixo do texto "Select..." (ou encolhido a um ponto, fora da tela) e não recebe o
    /// clique: aí o clique vai na caixa visível em volta dele.
    /// </summary>
    private static async Task OpenListAsync(ILocator locator)
    {
        try { await locator.ClickAsync(new LocatorClickOptions { Timeout = 3000 }); }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            var box = locator.Locator("xpath=ancestor::*[contains(@class,'select__control') or contains(@class,'-control')][1]");
            // Sem caixa em volta, ou com um aviso de cookies por cima (o clique não chega): o teclado abre a lista.
            if (await box.CountAsync() > 0)
                try { await box.ClickAsync(new LocatorClickOptions { Timeout = 3000 }); return; }
                catch (Exception covered) when (covered is PlaywrightException or TimeoutException) { }
            await locator.FocusAsync(new LocatorFocusOptions { Timeout = 3000 });
            await locator.PressAsync("ArrowDown", new LocatorPressOptions { Timeout = 3000 });
        }
    }

    /// <summary>A caixa de busca que a lista aberta trouxe (com o foco), ou <c>null</c>.</summary>
    private static async Task<ILocator?> ListSearchAsync(IFrame frame, string id, CancellationToken ct)
    {
        await Task.Delay(400, ct);
        try { return (await frame.EvaluateAsync<string>("(id) => window.__odr.listSearch(id)", id)).Length > 0 ? frame.Locator("[data-odr-search=\"1\"]").First : null; }
        catch (PlaywrightException) { return null; }
    }

    private async Task<List<(string Id, string Label)>> OpenOptionsAsync(IFrame frame, string id)
    {
        var frameIndex = _frames.First(kv => kv.Value == frame).Key;
        var json = await frame.EvaluateAsync<string>("([f, id]) => JSON.stringify(window.__odr.openOptions(f, id))", new object[] { frameIndex, id });
        return (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>().Select(o => (Str(o["id"]), Str(o["label"]))).ToList();
    }

    private async Task<List<(string Id, string Label)>> OwnedOptionsAsync(IFrame frame, string id)
    {
        var frameIndex = _frames.First(kv => kv.Value == frame).Key;
        var json = await frame.EvaluateAsync<string>("([f, id]) => JSON.stringify(window.__odr.ownedOptions(f, id))", new object[] { frameIndex, id });
        return (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>().Select(o => (Str(o["id"]), Str(o["label"]))).ToList();
    }

    /// <summary>Abre pelo teclado; se ainda não abrir, clica a opção por script. Só vale se o campo passar a mostrar a escolha.</summary>
    private async Task<bool> ChooseOwnedAsync(IFrame frame, ILocator locator, ApplyAction action, List<(string Id, string Label)> owned, CancellationToken ct)
    {
        if (ActionValidator.PickOption(owned.Select(o => o.Label).ToList(), action.Value) is not { } label) return false;
        try
        {
            await locator.PressAsync("Enter", new LocatorPressOptions { Timeout = 4000 });
            await Task.Delay(500, ct);
            var opened = await OpenOptionsAsync(frame, action.Id);
            if (!await ClickOptionAsync(frame, locator, opened, label))
                await frame.Locator($"[data-odr-id=\"{owned.First(o => o.Label == label).Id}\"]").First.EvaluateAsync("(el) => el.click()", null, new LocatorEvaluateOptions { Timeout = 4000 });
            await Task.Delay(500, ct);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { return false; }
        var shown = await frame.EvaluateAsync<string>("(id) => window.__odr.chosen(id)", action.Id);
        return ActionValidator.Fold(shown).Contains(ActionValidator.Fold(label), StringComparison.Ordinal);
    }

    private static async Task<bool> ClickOptionAsync(IFrame frame, ILocator locator, List<(string Id, string Label)> options, string wanted)
    {
        if (ActionValidator.PickOption(options.Select(o => o.Label).ToList(), wanted) is not { } label) return false;
        var option = frame.Locator($"[data-odr-id=\"{options.First(o => o.Label == label).Id}\"]").First;
        try { await option.ClickAsync(new LocatorClickOptions { Timeout = 6000 }); }
        // Opção à vista mas coberta por um aviso na página: o clique vai direto nela.
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            await option.EvaluateAsync("(el) => el.click()", null, new LocatorEvaluateOptions { Timeout = 4000 });
        }
        // O site pode mostrar só um pedaço da opção ("+55"): a opção inteira fica anotada no campo para a próxima leitura.
        try { await locator.EvaluateAsync("(el, label) => { el.dataset.odrChosen = label; }", label, new LocatorEvaluateOptions { Timeout = 2000 }); }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { /* o campo foi trocado depois da escolha */ }
        return true;
    }

    /// <summary>Fecha a lista saindo do campo; Esc só se ela continuar aberta (numa candidatura em janela, Esc pode fechar a janela).</summary>
    private static async Task CloseListAsync(IFrame frame, ILocator locator, string id)
    {
        await locator.EvaluateAsync("(el) => el.blur()");
        if (await frame.EvaluateAsync<bool>("(id) => window.__odr.isOpen(id)", id)) await locator.PressAsync("Escape");
    }

    public async Task<IReadOnlyList<string>> OptionsAsync(string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await RebindAsync(id);
        if (Locate(id) is not { } target) return [];
        var (frame, locator) = target;
        try
        {
            await OpenListAsync(locator);
            await Task.Delay(700, ct);
            // Lista com busca própria só desenha o começo (as 10 primeiras de 5 570 cidades): esse pedaço não é a lista. Sem opções, quem
            // responde escreve o valor e a escolha digita na busca.
            var searchable = await ListSearchAsync(frame, id, ct) is not null;
            var options = searchable ? [] : await OpenOptionsAsync(frame, id);
            if (!searchable && options.Count == 0) options = await OwnedOptionsAsync(frame, id);
            await CloseListAsync(frame, locator, id);
            return options.Select(o => o.Label).Distinct().ToList();
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { return []; }
    }

    public async Task<byte[]> ScreenshotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await _page.ScreenshotAsync(new PageScreenshotOptions { FullPage = true, Timeout = 20_000 });
    }

    public async Task<bool> ShowWindowAsync(bool visible, CancellationToken ct)
    {
        if (_headless) return false;
        ct.ThrowIfCancellationRequested();
        try
        {
            Shown = visible;
            await SetWindowAsync(_page, visible);
            if (visible) await _page.BringToFrontAsync();
            return true;
        }
        catch (PlaywrightException) { return false; }
    }

    public async Task<string> PageHtmlAsync(CancellationToken ct)
    {
        const int Max = 3_000_000;
        var builder = new System.Text.StringBuilder();
        foreach (var frame in _page.Frames)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var html = await frame.EvaluateAsync<string>("() => document.documentElement ? document.documentElement.outerHTML : ''");
                builder.Append($"\n<!-- ===== quadro: {frame.Url} ===== -->\n").Append(html);
            }
            catch (PlaywrightException) { }
            if (builder.Length > Max) break;
        }
        return builder.Length > Max ? builder.ToString(0, Max) : builder.ToString();
    }

    public async Task<byte[]> ViewportScreenshotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await _page.ScreenshotAsync(new PageScreenshotOptions { FullPage = false, Timeout = 20_000 });
    }

    // O que há num ponto da página: o controle clicável mais próximo, para o resgate recusar o que ele não pode apertar.
    private const string HitScript = """
        ([x, y]) => {
          const el = document.elementFromPoint(x, y);
          if (!el) return null;
          const hit = el.closest('button,a,input,select,textarea,label,[role=button],[role=radio],[role=checkbox],[role=option],[role=menuitemradio],[role=menuitemcheckbox],[role=switch]') || el;
          const control = hit.tagName === 'LABEL' ? hit.control : null;
          return {
            tag: hit.tagName.toLowerCase(),
            type: ((control || hit).getAttribute('type') || '').toLowerCase(),
            role: (hit.getAttribute('role') || '').toLowerCase(),
            text: String(hit.innerText || hit.value || hit.getAttribute('aria-label') || '').trim().slice(0, 120),
          };
        }
        """;

    private const string FocusScript = """
        () => {
          let a = document.activeElement;
          try { while (a && a.tagName === 'IFRAME' && a.contentDocument) a = a.contentDocument.activeElement; } catch (e) { return { known: false }; }
          if (!a || a === document.body) return { known: true, editable: false, password: false };
          const tag = a.tagName.toLowerCase();
          const type = (a.getAttribute('type') || '').toLowerCase();
          return { known: tag !== 'iframe', editable: tag === 'textarea' || tag === 'input' || a.isContentEditable === true || a.getAttribute('role') === 'combobox', password: type === 'password' };
        }
        """;

    public async Task<ActionOutcome> RescueActAsync(RescueAction action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            switch (action.Op)
            {
                case "click_point":
                {
                    if (!double.IsFinite(action.X) || !double.IsFinite(action.Y)) return new ActionOutcome(false, "coordenadas inválidas");
                    var size = await _page.EvaluateAsync<double[]>("() => [window.innerWidth, window.innerHeight]");
                    var x = (float)(Math.Clamp(action.X, 0, 1000) / 1000 * size[0]);
                    var y = (float)(Math.Clamp(action.Y, 0, 1000) / 1000 * size[1]);
                    // double: um float[] chega à página sem números ("non-finite") e todo clique por ponto do resgate falhava.
                    var hit = await _page.EvaluateAsync<JsonElement?>(HitScript, new double[] { x, y });
                    if (hit is not { ValueKind: JsonValueKind.Object } found) return new ActionOutcome(false, "não há nada nesse ponto");
                    string Field(string name) => found.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    var (tag, type, role, text) = (Field("tag"), Field("type"), Field("role"), Field("text"));
                    if (tag == "iframe") return new ActionOutcome(false, "o ponto está num quadro embutido: use o id do elemento");
                    if (type is "radio" or "checkbox" || role is "radio" or "checkbox" or "option" or "menuitemradio" or "menuitemcheckbox" or "switch" || tag == "option")
                        return new ActionOutcome(false, $"\"{Odradek.Core.Text.Take(text, 40)}\" responde uma pergunta: pergunte ao usuário");
                    if (ApplyRescue.LooksLikeSend(text))
                        return new ActionOutcome(false, $"\"{Odradek.Core.Text.Take(text, 40)}\" envia a candidatura: o resgate não envia");
                    if (ApplyRescue.LooksLikeOverwrite(text))
                        return new ActionOutcome(false, $"\"{Odradek.Core.Text.Take(text, 40)}\" substitui os dados guardados no site: não é clicado");
                    await HumanClickAsync(x, y, ct);
                    return new ActionOutcome(true, $"{tag} \"{Odradek.Core.Text.Take(text, 40)}\"");
                }
                case "type":
                {
                    var focus = await _page.EvaluateAsync<JsonElement?>(FocusScript);
                    if (focus is { ValueKind: JsonValueKind.Object } state)
                    {
                        bool Flag(string name) => state.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
                        if (Flag("password")) return new ActionOutcome(false, "o foco está num campo de senha");
                        if (Flag("known") && !Flag("editable")) return new ActionOutcome(false, "nenhum campo de texto em foco");
                    }
                    await _page.Keyboard.TypeAsync(action.Text, new KeyboardTypeOptions { Delay = Random.Shared.Next(60, 140) });
                    return new ActionOutcome(true);
                }
                case "press":
                    if (!ApplyRescue.Keys.Contains(action.Text, StringComparer.Ordinal)) return new ActionOutcome(false, $"tecla {action.Text} não permitida");
                    await _page.Keyboard.PressAsync(action.Text);
                    return new ActionOutcome(true);
                case "scroll":
                {
                    var height = await _page.EvaluateAsync<double>("() => window.innerHeight");
                    await _page.Mouse.WheelAsync(0, (float)(action.Text == "up" ? -height * 0.7 : height * 0.7));
                    return new ActionOutcome(true);
                }
                case "pick_option":
                    foreach (var frame in _page.Frames.Where(f => !f.IsDetached))
                    {
                        var candidates = new[]
                        {
                            frame.GetByRole(AriaRole.Option, new FrameGetByRoleOptions { Name = action.Text }),
                            frame.GetByRole(AriaRole.Menuitem, new FrameGetByRoleOptions { Name = action.Text }),
                            frame.GetByText(action.Text, new FrameGetByTextOptions { Exact = true }),
                        };
                        foreach (var candidate in candidates)
                        {
                            var first = candidate.First;
                            if (await candidate.CountAsync() == 0 || !await first.IsVisibleAsync()) continue;
                            await first.ClickAsync(new LocatorClickOptions { Timeout = 4000 });
                            return new ActionOutcome(true);
                        }
                    }
                    return new ActionOutcome(false, $"não achei a opção \"{Odradek.Core.Text.Take(action.Text, 40)}\" visível");
                default:
                    return new ActionOutcome(false, $"ação desconhecida {action.Op}");
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return new ActionOutcome(false, Odradek.Core.Text.Take(ex.Message.Split('\n')[0], 200));
        }
    }

    public async Task AddCookiesAsync(IReadOnlyList<BrowserCookie> cookies, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var converted = cookies.Where(c => c.Name.Length > 0).Select(c =>
        {
            var hostOnly = !c.Domain.StartsWith('.');
            var cookie = new Cookie
            {
                Name = c.Name, Value = c.Value, HttpOnly = c.HttpOnly, Secure = c.Secure,
                SameSite = c.SameSite switch { "no_restriction" => SameSiteAttribute.None, "strict" => SameSiteAttribute.Strict, _ => SameSiteAttribute.Lax },
                Expires = c.ExpirationDate is { } exp ? (float)exp : -1,
            };
            // Cookie só do host (sem ponto) entra pela URL, como o navegador a guardou; os de domínio, pelo domínio.
            if (hostOnly) cookie.Url = $"{(c.Secure || c.Name.StartsWith("__Host-", StringComparison.Ordinal) ? "https" : "http")}://{c.Domain}{(c.Path.Length > 0 ? c.Path : "/")}";
            else { cookie.Domain = c.Domain; cookie.Path = c.Path.Length > 0 ? c.Path : "/"; }
            if (cookie.SameSite == SameSiteAttribute.None) cookie.Secure = true;
            return cookie;
        }).ToList();
        if (converted.Count > 0) await _context.AddCookiesAsync(converted);
    }

    /// <summary>
    /// O login do Workday vive em cookie de sessão, que o navegador apaga ao fechar: a conta era pedida de novo a cada candidatura. Ele ganha
    /// validade de 12 horas e passa a ficar no perfil da automação (o site ainda pode encerrar a sessão antes).
    /// </summary>
    private async Task KeepSessionsAsync()
    {
        try
        {
            var until = (float)DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds();
            var keep = (await _context.CookiesAsync())
                .Where(c => c.Expires <= 0 && c.Domain.EndsWith(".myworkdayjobs.com", StringComparison.OrdinalIgnoreCase) && !PageDetectors.ClientBound(c.Name))
                .Select(c => new Cookie { Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path, Expires = until, HttpOnly = c.HttpOnly, Secure = c.Secure, SameSite = c.SameSite })
                .ToList();
            if (keep.Count > 0) await _context.AddCookiesAsync(keep);
        }
        catch (PlaywrightException) { /* o navegador já fechou */ }
    }

    public async ValueTask DisposeAsync()
    {
        await KeepSessionsAsync();
        try { await _context.CloseAsync(); } catch (Exception) { }
        _playwright.Dispose();
    }
}
