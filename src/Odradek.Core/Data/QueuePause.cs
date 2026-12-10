namespace Odradek.Core.Data;

/// <summary>"Parar tudo" das abas de Filas. Fica nas configurações: uma fila parada continua parada depois de fechar e abrir o app.</summary>
public static class QueuePause
{
    public const string Ai = "queue_paused_ai";
    public const string Apply = "queue_paused_apply";
    public const string LinkedIn = "queue_paused_linkedin";

    /// <summary>
    /// "Parar este item": ele continua pendente, marcado para um horário que não chega (nas filas de IA e de candidaturas), e assim
    /// continua parado depois de reabrir o app, sem mudar o esquema do banco.
    /// </summary>
    public const string HeldAt = "9999-01-01T00:00:00+00:00";

    public static bool IsHeld(string? nextRunAt) => nextRunAt?.StartsWith("9999", StringComparison.Ordinal) == true;

    public static bool IsPaused(Database db, string queue) => new SettingsStore(db).Get(queue) == "1";
    public static void Set(Database db, string queue, bool paused) => new SettingsStore(db).Set(queue, paused ? "1" : "0");
}
