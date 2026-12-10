namespace Odradek.Core.Ai;

/// <summary>Falha de IA com o que a cadeia de modelos precisa saber (porte do <c>RuntimeError</c> com atributos do Python).</summary>
public class AiException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Status HTTP do provedor, quando houve resposta.</summary>
    public int? HttpStatus { get; init; }

    /// <summary>Queda de rede ou timeout: costuma passar em segundos.</summary>
    public bool Transient { get; init; }

    /// <summary>Preenchido no erro final da cadeia: vale repetir tudo depois de uma pausa?</summary>
    public bool ChainTransient { get; set; }

    /// <summary>Quanto o provedor pediu para esperar (cabeçalho <c>Retry-After</c>), quando mandou.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>O 429 é de cota do dia, não do minuto: só volta na virada do dia.</summary>
    public bool DailyQuota { get; init; }

    /// <summary>
    /// A fila pausa o tipo inteiro quando a IA fica indisponível (o resto não falha em série). Falso quando o item só espera o provedor principal
    /// (confirmação de um descarte de reserva): as vagas novas ainda podem ser julgadas pelos modelos de reserva e não devem ficar paradas por isso.
    /// </summary>
    public bool PausesQueue { get; init; } = true;
}

/// <summary>Chave ausente, cota esgotada, autenticação ou provedor fora do ar. A fila repete depois.</summary>
public class AiUnavailableException(string message, Exception? inner = null) : AiException(message, inner);

/// <summary>O modelo respondeu, mas com JSON inválido ou truncado mesmo após as repetições. Também é repetido pela fila.</summary>
public sealed class AiResponseException(string message, Exception? inner = null) : AiUnavailableException(message, inner);
