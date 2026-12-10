using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Odradek.Core.Ai;

/// <summary>
/// O ChatGPT/Codex instalado neste computador como provedor de IA: roda <c>codex exec</c> sem interface, com o login que o próprio Codex já tem
/// (nada de chave de API) e devolve a última mensagem. Cada chamada abre um processo do agente (alguns segundos e ~3,5 mil tokens de instruções
/// fixas), então serve melhor para poucas chamadas grandes do que para muitas pequenas. O consumo conta no limite da conta do ChatGPT.
/// </summary>
internal static class CodexCli
{
    public const string EnvPath = "ODRADEK_CODEX_PATH";
    private static string? _found;
    private static readonly object Gate = new();

    // Sem isso o modelo age como agente (lê arquivos, roda comandos) em vez de só responder.
    private const string Preamble =
        "You are a stateless text-processing function, not a coding agent. Do not run commands, read files, browse or use any tool. " +
        "Answer only with what the task below asks for.\n\n";

    /// <summary>Esforço de raciocínio do Codex (<c>low</c>, <c>medium</c>, <c>high</c>), padrão low; a variável existe para repetir a comparação.</summary>
    private static string Effort => Environment.GetEnvironmentVariable("ODRADEK_CODEX_EFFORT") is { Length: > 0 } e ? e : "low"; // low empatou ou superou medium e high na triagem (60% contra 50% de concordância) e responde mais rápido que ambos

    /// <summary>Caminho do <c>codex.exe</c>: variável de ambiente, PATH ou o pacote do app instalado (a pasta tem a versão no nome, então não dá para fixar).</summary>
    public static string? Find()
    {
        lock (Gate)
        {
            if (_found is not null && File.Exists(_found)) return _found;
            var env = (Environment.GetEnvironmentVariable(EnvPath) ?? "").Trim().Trim('"');
            if (env.Length > 0 && File.Exists(env)) return _found = env;
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), "codex.exe");
                    if (File.Exists(candidate)) return _found = candidate;
                }
                catch (ArgumentException) { }
            }
            return _found = FromAppPackage();
        }
    }

    /// <summary>A pasta WindowsApps não pode ser listada por um app comum; o PowerShell sabe onde o pacote está.</summary>
    private static string? FromAppPackage()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var info = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"(Get-AppxPackage -Name 'OpenAI.Codex' | Select-Object -First 1).InstallLocation\"")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var process = Process.Start(info);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEnd().Trim();
            if (!process.WaitForExit(15000)) { process.Kill(true); return null; }
            if (output.Length == 0) return null;
            var path = Path.Combine(output, "app", "resources", "codex.exe");
            return File.Exists(path) ? path : null;
        }
        catch (Exception) { return null; }
    }

    private static readonly string[] LimitHints = ["usage limit", "rate limit", "limit reached", "quota", "too many requests", "try again in", "try again later", "429"];

    /// <summary>Uma chamada. <paramref name="schema"/> (já em modo estrito) faz o Codex devolver só o JSON; sem ele, volta o texto.</summary>
    public static async Task<string> RunAsync(string model, string prompt, JsonObject? schema, bool calibrate, (byte[] Data, string Mime)? image, TimeSpan timeout, CancellationToken ct)
    {
        var exe = Find() ?? throw new AiUnavailableException(
            "IA indisponível: o app do ChatGPT/Codex não foi encontrado neste computador (instale-o e entre na sua conta, ou aponte o codex.exe em a variável ODRADEK_CODEX_PATH).");
        var work = Path.Combine(Path.GetTempPath(), "odradek-codex", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work); // pasta vazia: o agente não tem nada do seu projeto para ler
        try
        {
            var reply = Path.Combine(work, "reply.txt");
            var info = new ProcessStartInfo(exe)
            {
                WorkingDirectory = work, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in new[] { "exec", "--ephemeral", "--skip-git-repo-check", "--ignore-user-config", "--ignore-rules", "--color", "never", "-s", "read-only",
                "-c", "approval_policy=\"never\"", "-c", $"model_reasoning_effort=\"{Effort}\"", "-m", model, "-o", reply })
                info.ArgumentList.Add(arg);
            if (schema is not null)
            {
                var schemaFile = Path.Combine(work, "schema.json");
                await File.WriteAllTextAsync(schemaFile, schema.ToJsonString(), ct);
                info.ArgumentList.Add("--output-schema"); info.ArgumentList.Add(schemaFile);
            }
            if (image is { } shot)
            {
                var imageFile = Path.Combine(work, shot.Mime.Contains("jpeg", StringComparison.OrdinalIgnoreCase) ? "image.jpg" : "image.png");
                await File.WriteAllBytesAsync(imageFile, shot.Data, ct);
                info.ArgumentList.Add("-i"); info.ArgumentList.Add(imageFile);
            }
            info.ArgumentList.Add("-"); // o prompt vem pela entrada padrão (pode passar de 60 mil caracteres)

            using var process = new Process { StartInfo = info };
            var stderr = new StringBuilder();
            var stdout = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (stdout) stdout.AppendLine(e.Data); };
            try { process.Start(); }
            catch (Exception exc) when (exc is System.ComponentModel.Win32Exception or InvalidOperationException)
            { throw new AiUnavailableException("IA indisponível: não foi possível abrir o Codex (" + exc.Message + ").", exc); }
            process.BeginErrorReadLine(); process.BeginOutputReadLine();
            await process.StandardInput.WriteAsync(Preamble + (calibrate ? AiCalibration.For(schema) : "") + prompt);
            process.StandardInput.Close();

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch (Exception) { }
                if (ct.IsCancellationRequested) throw;
                throw new AiUnavailableException($"IA indisponível: o Codex não respondeu em {timeout.TotalSeconds:0} s.") { Transient = true };
            }
            process.WaitForExit(); // esvazia os leitores assíncronos

            var text = File.Exists(reply) ? (await File.ReadAllTextAsync(reply, ct)).Trim() : "";
            if (process.ExitCode == 0 && text.Length > 0) return text;

            string diagnostics;
            lock (stderr) lock (stdout) diagnostics = (stderr.ToString() + stdout.ToString()).Trim();
            var lower = diagnostics.ToLowerInvariant();
            var quota = LimitHints.Any(lower.Contains);
            var summary = Core.Text.Take(diagnostics.Replace("\r", " ").Replace('\n', ' '), 300);
            if (quota)
                throw new AiUnavailableException($"IA indisponível: limite da conta do ChatGPT/Codex atingido ({summary})") { HttpStatus = 429, DailyQuota = lower.Contains("daily") || lower.Contains("usage limit") };
            if (lower.Contains("not logged in") || lower.Contains("log in") || lower.Contains("login") || lower.Contains("unauthorized") || lower.Contains("401"))
                throw new AiUnavailableException($"IA indisponível: o Codex não está com a conta do ChatGPT conectada ({summary})") { HttpStatus = 401 };
            throw new AiResponseException(process.ExitCode == 0 ? "IA indisponível: resposta vazia do Codex." : $"IA indisponível: o Codex terminou com erro {process.ExitCode} ({summary}).");
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (Exception) { }
        }
    }
}
