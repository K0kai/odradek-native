using Dapper;
using Odradek.Core.Data;
using Odradek.Core.Queue;

namespace Odradek.Core.Actions;

/// <summary>
/// Operações da fila de IA no banco (<c>jobs/job_queue.py</c>: enqueue, cancel, retry, clear). Os workers que executam os itens
/// chegam na etapa 4; aqui só o que o painel pede. Cada mudança é registrada em <c>event_logs</c> com source "queue", o que
/// também avisa as telas (<see cref="QueueChanged"/>).
/// </summary>
/// <summary>(workers, tentativas máximas, validade em horas) das configurações, com os mesmos limites e padrões do Python.</summary>
public static class QueueLimits
{
    public static (int Workers, int MaxAttempts, int TtlHours) Read(Database db)
    {
        var cfg = new SettingsStore(db).All();
        int Value(string key, int fallback, int lo, int hi)
        {
            var raw = cfg.TryGetValue(key, out var v) ? v : fallback.ToString();
            if (string.IsNullOrEmpty(raw)) return fallback;
            return int.TryParse(raw.Trim(), out var n) ? Math.Clamp(n, lo, hi) : fallback;
        }
        return (Value("queue_max_workers", 3, 1, 8), Value("queue_max_attempts", 40, 1, 200), Value("queue_ttl_hours", 24, 1, 168));
    }
}

public sealed class QueueActions(Database db)
{
    public const string KindApply = "job_apply";
    public const string KindResume = "resume_analysis";
    public const string KindSupportDoc = "support_doc_analysis";

    private readonly EventLogStore _log = new(db);

    private static string Iso(DateTime utc) => Clock.ToIso(utc);

    private (int Workers, int MaxAttempts, int TtlHours) Limits() => QueueLimits.Read(db);

    /// <summary>Cria um item pendente; com <paramref name="dedupeKey"/> reaproveita um item ativo do mesmo tipo e chave.</summary>
    public long Enqueue(string kind, IReadOnlyList<KeyValuePair<string, object?>> payload, string? dedupeKey = null)
    {
        if (kind is not (KindApply or KindResume or KindSupportDoc or "worth_reverify")) throw new ActionException($"Tipo de job desconhecido: {kind}");
        var (_, maxAttempts, ttlHours) = Limits();
        var now = DateTime.UtcNow;
        var fields = payload.ToList();
        if (!string.IsNullOrEmpty(dedupeKey))
        {
            fields.Add(new("_dedupe", dedupeKey));
            using var check = db.Open();
            var existing = check.ExecuteScalar<long?>(
                "SELECT id FROM queue_jobs WHERE kind=@kind AND status IN ('pending','running','retry_wait') AND payload LIKE @like ORDER BY id DESC LIMIT 1",
                new { kind, like = $"%\"{dedupeKey}\"%" });
            if (existing is { } id)
            {
                _log.Add("info", "queue", $"Job #{id} ({kind}) já na fila; reutilizando.");
                QueueRuntime.Wake(db);
                return id;
            }
        }
        long created;
        using (var connection = db.Open())
            created = connection.ExecuteScalar<long>(
                @"INSERT INTO queue_jobs(kind,payload,status,attempts,max_attempts,next_run_at,expires_at,last_error,result,created_at,updated_at)
                  VALUES(@kind,@payload,'pending',0,@maxAttempts,@now,@expires,'','',@now,@now) RETURNING id",
                new { kind, payload = PyJson.Dumps(fields), maxAttempts, now = Iso(now), expires = Iso(now.AddHours(ttlHours)) });
        _log.Add("info", "queue", $"Enfileirado #{created} ({kind}).");
        QueueRuntime.Wake(db);
        return created;
    }

    /// <summary>"Parar tudo": nada novo começa, e o que está rodando é interrompido e volta a pendente.</summary>
    public void Pause()
    {
        QueuePause.Set(db, QueuePause.Ai, true);
        QueueRuntime.UnreleaseAll(db);
        foreach (var id in QueueRuntime.RunningIds(db)) QueueRuntime.Hold(db, id);
        _log.Add("info", "queue", "Fila parada por você.");
        QueueRuntime.Wake(db);
    }

    public void Resume()
    {
        var (_, _, ttlHours) = Limits();
        var now = DateTime.UtcNow;
        using (var connection = db.Open()) // o tempo parado não conta na validade: sem isto, retomar no dia seguinte expiraria tudo
            connection.Execute("UPDATE queue_jobs SET expires_at=@expires, updated_at=@now WHERE status IN ('pending','retry_wait') AND expires_at < @expires",
                new { now = Iso(now), expires = Iso(now.AddHours(ttlHours)) });
        QueuePause.Set(db, QueuePause.Ai, false);
        QueueRuntime.UnreleaseAll(db);
        _log.Add("info", "queue", "Fila retomada.");
        QueueRuntime.Wake(db);
    }

    /// <summary>"Parar este item": ele não começa (ou é interrompido) e o resto da fila segue. Volta com <see cref="ResumeOne"/>.</summary>
    public bool StopOne(long id)
    {
        QueueRuntime.Unrelease(db, id);
        if (QueueRuntime.IsRunning(db, id))
        {
            QueueRuntime.RequestStop(db, id);
            QueueRuntime.Hold(db, id);
        }
        else
        {
            using var connection = db.Open();
            if (connection.Execute("UPDATE queue_jobs SET status='pending', next_run_at=@held, expires_at=@held, updated_at=@now WHERE id=@id AND status IN ('pending','retry_wait')",
                    new { held = QueuePause.HeldAt, now = Iso(DateTime.UtcNow), id }) == 0) return false;
        }
        _log.Add("info", "queue", $"Job #{id} parado por você.");
        QueueRuntime.Wake(db);
        return true;
    }

    /// <summary>"Retomar este item": ele volta a andar; com a fila parada, só ele.</summary>
    public bool ResumeOne(long id)
    {
        var (_, _, ttlHours) = Limits();
        var now = DateTime.UtcNow;
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute("UPDATE queue_jobs SET status='pending', next_run_at=@now, expires_at=@expires, updated_at=@now WHERE id=@id AND status IN ('pending','retry_wait')",
                new { now = Iso(now), expires = Iso(now.AddHours(ttlHours)), id });
        if (rows == 0) return false;
        if (QueuePause.IsPaused(db, QueuePause.Ai)) QueueRuntime.Release(db, id);
        _log.Add("info", "queue", $"Job #{id} retomado por você.");
        QueueRuntime.Wake(db);
        return true;
    }

    /// <summary>As situações do "Cancelar em lote" da fila de IA.</summary>
    public static readonly (string Key, string Label)[] CancelOptions =
        [("pending", "Pendentes"), ("running", "Em execução"), ("retry_wait", "Aguardando nova tentativa"), ("stopped", "Parados por você")];

    private List<(long Id, string Key)> CancelRows(string kind)
    {
        using var connection = db.Open();
        return connection.Query<(long Id, string Status, string NextRunAt)>(
                "SELECT id, status, next_run_at FROM queue_jobs WHERE status IN ('pending','running','retry_wait') AND (@kind='' OR kind=@kind)", new { kind })
            .Select(r => (r.Id, QueuePause.IsHeld(r.NextRunAt) ? "stopped" : r.Status)).ToList();
    }

    /// <summary>Quantos itens há em cada situação (<paramref name="kind"/> vazio = todos os tipos).</summary>
    public Dictionary<string, int> CancelCounts(string kind = "") => CancelRows(kind).GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.Count());

    public int CancelMany(IReadOnlyCollection<string> situations, string kind = "")
    {
        var ids = CancelRows(kind).Where(r => situations.Contains(r.Key)).Select(r => r.Id).ToList();
        if (ids.Count == 0) return 0;
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute(
                @"UPDATE queue_jobs SET status='cancelled', updated_at=@now, last_error=COALESCE(NULLIF(last_error,''),'Cancelado manualmente')
                  WHERE id IN @ids AND status IN ('pending','retry_wait','running')", new { now = Iso(DateTime.UtcNow), ids });
        foreach (var id in ids)
        {
            QueueRuntime.Unrelease(db, id);
            QueueRuntime.Interrupt(db, id);
        }
        _log.Add("warning", "queue", $"{rows} job(s) cancelado(s) em lote.");
        return rows;
    }

    /// <summary>Um item da fila de triagem com os dados da vaga, para a lista do "Ignorar em lote".</summary>
    public sealed record TriageItem(long QueueId, long JobId, string Title, string Company, string Location, string Source);

    /// <summary>
    /// Itens de triagem que ainda não começaram (pendentes, aguardando nova tentativa ou parados por você). Com <paramref name="titleContains"/>,
    /// só os de título que contém o texto (sem acento nem diferença de maiúsculas).
    /// </summary>
    public IReadOnlyList<TriageItem> ActiveTriageItems(string titleContains = "")
    {
        List<TriageItem> rows;
        using (var connection = db.Open())
            // Mapeado à mão: sem nenhuma linha, o SQLite não sabe o tipo das colunas calculadas (COALESCE) e o Dapper falha ao montar o registro.
            rows = connection.Query(
                    @"SELECT q.id AS QueueId, j.id AS JobId, COALESCE(j.title,'') AS Title, COALESCE(j.company,'') AS Company, COALESCE(j.location,'') AS Location, COALESCE(j.source,'') AS Source
                      FROM queue_jobs q JOIN jobs j ON j.id = json_extract(q.payload,'$.job_id')
                      WHERE q.kind=@kind AND q.status IN ('pending','retry_wait') ORDER BY q.id", new { kind = KindApply })
                .Select(r => new TriageItem((long)r.QueueId, (long)r.JobId, (string)r.Title, (string)r.Company, (string)r.Location, (string)r.Source)).ToList();
        var needle = Text.NormalizeText(titleContains);
        return needle.Length == 0 ? rows : rows.Where(r => $" {Text.NormalizeText(r.Title)} ".Contains(needle, StringComparison.Ordinal)).ToList();
    }

    /// <summary>Cancela os itens e marca as vagas como ignoradas com a nota, sem chamar a IA. Devolve quantas vagas foram ignoradas.</summary>
    public int IgnoreJobs(IReadOnlyCollection<long> queueIds, Func<TriageItem, string> note)
    {
        var items = ActiveTriageItems().Where(i => queueIds.Contains(i.QueueId)).ToList();
        if (items.Count == 0) return 0;
        var now = Iso(DateTime.UtcNow);
        using (var connection = db.Open())
        using (var tx = connection.BeginTransaction())
        {
            foreach (var item in items)
            {
                var text = note(item);
                connection.Execute(
                    "UPDATE queue_jobs SET status='cancelled', updated_at=@now, last_error=@text WHERE id=@id AND status IN ('pending','retry_wait')",
                    new { now, text, id = item.QueueId }, tx);
                connection.Execute("UPDATE jobs SET status='ignored', notes=@text WHERE id=@jobId AND status IN ('new','review')", new { text, jobId = item.JobId }, tx);
            }
            tx.Commit();
        }
        foreach (var item in items)
        {
            QueueRuntime.Unrelease(db, item.QueueId);
            QueueRuntime.Interrupt(db, item.QueueId);
        }
        db.Bus.Publish(new JobsChanged(items.Select(i => i.JobId).ToArray()));
        _log.Add("info", "queue", $"{items.Count} vaga(s) ignorada(s) sem IA e retirada(s) da fila.");
        return items.Count;
    }

    /// <summary>
    /// Você decide no lugar da IA um item de triagem que ainda não começou (pendente, aguardando nova tentativa, guardado esperando o Gemini ou parado
    /// por você). Aprovar manda a vaga para "Vale a pena olhar" (e para a candidatura automática, se ligada), como uma aprovação da triagem; descartar a
    /// manda para as ignoradas. O item sai da fila como concluído e nenhuma IA é chamada. Devolve o texto para o aviso, ou nulo se o item não pode mais
    /// ser decidido (já começou, terminou ou não é de triagem).
    /// </summary>
    public string? Decide(long queueId, bool approve)
    {
        if (QueueRuntime.IsRunning(db, queueId)) return null; // em execução: a IA já está decidindo
        var item = ActiveTriageItems().FirstOrDefault(i => i.QueueId == queueId);
        if (item is null) return null;
        var now = Iso(DateTime.UtcNow);
        var verdict = approve ? "Aprovada por você na fila (sem IA)." : "Descartada por você na fila (sem IA).";
        string? before;
        using (var connection = db.Open())
        using (var tx = connection.BeginTransaction())
        {
            before = connection.ExecuteScalar<string?>("SELECT notes FROM jobs WHERE id=@jobId", new { jobId = item.JobId }, tx);
            // Um descarte provisório de reserva continua na nota, para você ver o que a IA tinha dito.
            var note = Text.Take((before ?? "").StartsWith("Descarte provisório", StringComparison.Ordinal) ? $"{verdict} Antes: {before}" : verdict, 900);
            var moved = connection.Execute("UPDATE jobs SET status=@status, notes=@note WHERE id=@jobId AND status IN ('new','review')",
                new { status = approve ? "worth" : "ignored", note, jobId = item.JobId }, tx);
            if (moved == 0) return null; // a vaga já saiu da triagem por outro caminho
            if (connection.Execute("UPDATE queue_jobs SET status='succeeded', result=@verdict, last_error='', updated_at=@now WHERE id=@id AND status IN ('pending','retry_wait')",
                    new { verdict, now, id = queueId }, tx) == 0) return null;
            tx.Commit();
        }
        QueueRuntime.Unrelease(db, queueId);
        db.Bus.Publish(new JobsChanged([item.JobId]));
        db.Bus.Publish(new QueueChanged(queueId));
        _log.Add("info", "queue", $"Vaga #{item.JobId} {(approve ? "aprovada" : "descartada")} por você na fila (item #{queueId}), sem IA.");
        if (!approve) return $"Vaga descartada: {item.Title}.";
        var applying = false;
        try
        {
            if (new SettingsStore(db).Get("auto_apply_browser") == "1" && new Apply.ApplyStore(db).Enqueue(item.JobId, "vaga aprovada por você na fila") is not null)
            {
                applying = true;
                Apply.ApplyRuntime.Wake();
            }
        }
        catch (Exception ex) { _log.Add("warning", "auto-apply", $"Vaga #{item.JobId}: não entrou na fila da candidatura automática: {ex.Message}"); }
        return applying ? $"Vaga aprovada e enviada para a candidatura automática: {item.Title}." : $"Vaga aprovada; está em 'Vale a pena olhar': {item.Title}.";
    }

    /// <summary>Aplica a lista negra de títulos (<c>title_blocklist</c>) à fila: o que casa é ignorado sem gastar IA.</summary>
    public int IgnoreBlockedTitles()
    {
        var terms = TitleFilter.Terms(new SettingsStore(db).Get(TitleFilter.SettingKey));
        if (terms.Count == 0) return 0;
        var matched = ActiveTriageItems().Select(i => (Item: i, Term: TitleFilter.BlockedTerm(i.Title, terms))).Where(m => m.Term.Length > 0).ToList();
        var byQueue = matched.ToDictionary(m => m.Item.QueueId, m => m.Term);
        return IgnoreJobs(byQueue.Keys.ToList(), item => $"Título bloqueado: {byQueue[item.QueueId]}.");
    }

    public bool Cancel(long id)
    {
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute(
                @"UPDATE queue_jobs SET status='cancelled', updated_at=@now, last_error=COALESCE(NULLIF(last_error,''),'Cancelado manualmente')
                  WHERE id=@id AND status IN ('pending','retry_wait','running')", new { now = Iso(DateTime.UtcNow), id });
        if (rows > 0)
        {
            QueueRuntime.Unrelease(db, id);
            QueueRuntime.Interrupt(db, id); // se está rodando neste processo, as chamadas em andamento são abortadas
            _log.Add("warning", "queue", $"Job #{id} cancelado.");
        }
        return rows > 0;
    }

    public bool RetryNow(long id)
    {
        if (QueueRuntime.IsRunning(db, id)) return false; // executando agora neste processo: cancele primeiro
        var (_, maxAttempts, ttlHours) = Limits();
        var now = DateTime.UtcNow;
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute(
                @"UPDATE queue_jobs SET status='pending', next_run_at=@now, expires_at=@expires, updated_at=@now, last_error='', attempts=0, max_attempts=@maxAttempts, result=''
                  WHERE id=@id AND kind!='linkedin_apply' AND status IN ('retry_wait','failed','cancelled','running')",
                new { now = Iso(now), expires = Iso(now.AddHours(ttlHours)), maxAttempts, id });
        if (rows > 0)
        {
            _log.Add("info", "queue", $"Job #{id} reenfileirado para execução imediata.");
            QueueRuntime.Wake(db);
        }
        return rows > 0;
    }

    public int RetryAll()
    {
        var (_, maxAttempts, ttlHours) = Limits();
        var now = DateTime.UtcNow;
        int rows;
        using (var connection = db.Open())
        {
            var live = QueueRuntime.RunningIds(db);
            var ids = connection.Query<long>("SELECT id FROM queue_jobs WHERE kind!='linkedin_apply' AND status IN ('failed','cancelled','retry_wait','running')")
                .Where(i => !live.Contains(i)).ToList();
            if (ids.Count == 0) return 0;
            rows = connection.Execute(
                @"UPDATE queue_jobs SET status='pending', next_run_at=@now, expires_at=@expires, updated_at=@now, last_error='', attempts=0, max_attempts=@maxAttempts, result=''
                  WHERE id IN @ids", new { now = Iso(now), expires = Iso(now.AddHours(ttlHours)), maxAttempts, ids });
        }
        if (rows > 0)
        {
            _log.Add("info", "queue", $"{rows} job(s) reenfileirado(s) em lote.");
            QueueRuntime.Wake(db);
        }
        return rows;
    }

    public int ClearTerminal()
    {
        int rows;
        using (var connection = db.Open())
            rows = connection.Execute("DELETE FROM queue_jobs WHERE status IN ('succeeded','failed','cancelled')");
        _log.Add("info", "queue", $"Removidos {rows} job(s) concluídos/falhos/cancelados.");
        return rows;
    }

    /// <summary>"Triar vagas novas": enfileira as vagas 'new' (países com viés e mais recentes primeiro) e as move para 'review'.</summary>
    public string EvaluateNew(int? limit = null)
    {
        var settings = new SettingsStore(db).All();
        List<(long Id, string? Location, string? PostedAt)> rows;
        using (var connection = db.Open())
            rows = connection.Query<(long, string?, string?)>("SELECT id, location, posted_at FROM jobs WHERE status='new'").ToList();
        if (rows.Count == 0) return "nenhuma vaga nova para enfileirar";
        var preferred = Geo.PreferredCountries(settings.GetValueOrDefault("linkedin_preferred_countries"));
        var ordered = rows.Select(r => (Row: r, Key: Geo.RecencyKey(r.Location, r.PostedAt, preferred)))
            .OrderBy(x => x.Key.Group).ThenBy(x => x.Key.Age).ThenByDescending(x => x.Row.Id).Select(x => x.Row).ToList();
        var remaining = limit is null ? 0 : Math.Max(ordered.Count - limit.Value, 0);
        if (limit is not null) ordered = ordered.Take(limit.Value).ToList();
        foreach (var row in ordered)
        {
            Enqueue(KindApply, [new("job_id", row.Id)], $"apply:{row.Id}");
            using var connection = db.Open();
            connection.Execute("UPDATE jobs SET status='review', notes=@notes WHERE id=@id AND status='new'",
                new { notes = "Na fila de triagem (processada pelos workers da fila).", id = row.Id });
        }
        db.Bus.Publish(new JobsChanged([]));
        var workers = settings.TryGetValue("queue_max_workers", out var w) ? w : "3";
        var note = $"{ordered.Count} vaga(s) enfileirada(s) para triagem (até {workers} worker(s) em paralelo)";
        if (remaining > 0) note += $"; limite atingido, {remaining} vaga(s) nova(s) ficaram para a próxima execução";
        return note;
    }
}
