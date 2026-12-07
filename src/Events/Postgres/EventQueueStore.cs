using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using PiAgent.Events.Delivery;

namespace PiAgent.Events.Postgres;

/// <summary>
/// The Postgres event log: one store implementing the producer side (IEventLog), the
/// delivery side (IEventQueue) and the read side (IEventReader). Idempotent DDL at
/// startup — the formal baseline migration lands with the stage-3 schema reset (docs/adr/0004).
/// </summary>
public sealed class EventQueueStore : IEventLog, IEventQueue, IEventReader
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger<EventQueueStore> _logger;

    public EventQueueStore(IOptions<EventLogOptions> options, ILogger<EventQueueStore> logger)
    {
        Console.Error.Flush();
        _dataSource = NpgsqlDataSource.Create(options.Value.ConnectionString);
        _logger = logger;
    }

    // ---- producer side ---------------------------------------------------------

    public async Task<long> AppendAsync<TEvent>(TEvent evt, CancellationToken ct) where TEvent : IEvent
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var id = await AppendCoreAsync(conn, tx, evt, txCausationId: null, ct);
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task<long> AppendAsync<TEvent>(TEvent evt, IEventTransaction tx, CancellationToken ct)
        where TEvent : IEvent
    {
        var txImpl = (EventTransaction)tx;
        return await AppendCoreAsync(txImpl.Connection, txImpl.Transaction, evt, txImpl.CausationId, ct);
    }

    public async Task<IEventTransaction> BeginTransactionAsync(long? causationEventId, CancellationToken ct)
    {
        var conn = await _dataSource.OpenConnectionAsync(ct);
        var tx = await conn.BeginTransactionAsync(ct);
        return new EventTransaction(conn, tx, causationEventId);
    }

    /// <summary>
    /// Wraps a caller-owned Npgsql transaction so event appends commit atomically with
    /// the caller's state change (docs/eventlog.md invariant 6) — the Orchestrator's
    /// unit-of-work uses this to share one transaction across stores.
    /// </summary>
    public IEventTransaction WrapTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction, long? causationEventId = null) =>
        new EventTransaction(connection, transaction, causationEventId);

    /// <summary>Underlying Npgsql transaction of a store-created IEventTransaction (or null for foreign ones).</summary>
    public static (NpgsqlConnection? Connection, NpgsqlTransaction? Transaction) Unwrap(IEventTransaction tx) =>
        tx is EventTransaction own ? (own.Connection, own.Transaction) : (null, null);

    private static async Task<long> AppendCoreAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, IEvent evt, long? txCausationId, CancellationToken ct)
    {
        // Deterministic-eventId dedup: the Runtime Bridge's spool redelivery repeats the
        // callback's eventId verbatim, and the sync's overlap window repeats the
        // content-fingerprinted eventIds of its records (docs/github-sync.md). ON CONFLICT DO
        // NOTHING keeps the row unique and the existing row's id is returned, so no consumer
        // sees a duplicate. The eventId is read from the typed payload — the same value the
        // unique indexes read from the serialized JSON. The key is SCOPED by the run (docs/
        // run-session-id.md): a continued session reuses one pi session id across resumed runs,
        // so a run-less (type, eventId) key would swallow a later run's terminal as an earlier
        // run's redelivery — run-scoped events dedup on (type, run_id, eventId), run-less ones
        // (the sync fingerprints) keep the global key. Both partial indexes are caught by the
        // target-less ON CONFLICT; the redelivered lookup mirrors the scope via NOT DISTINCT.
        var payload = EventRegistry.Serialize(evt);
        var root = evt as RootEvent;
        // correlation (docs/event-correlation.md): the event carries what it knows at
        // creation; the transaction's processed event is the default causation
        const string sql = """
            WITH inserted AS (
                INSERT INTO events (stream, type, payload, workflow_id, run_id, causation_id)
                VALUES (@stream, @type, @payload::jsonb, @workflow_id, @run_id, @causation_id)
                ON CONFLICT DO NOTHING
                RETURNING id
            ), redelivered AS (
                SELECT id FROM events
                WHERE type = @type AND @event_id::text IS NOT NULL
                                   AND payload->>'eventId' = @event_id
                                   AND run_id IS NOT DISTINCT FROM @run_id
            )
            SELECT id FROM inserted
            UNION ALL
            SELECT id FROM redelivered
            LIMIT 1
            """;
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("stream", evt.StreamKey);
        cmd.Parameters.AddWithValue("type", EventRegistry.TypeName(evt.GetType()));
        cmd.Parameters.AddWithValue("payload", payload);
        cmd.Parameters.AddWithValue("event_id", (object?)root?.EventId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("workflow_id", (object?)root?.WorkflowId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("run_id", (object?)root?.RunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("causation_id", (object?)root?.CausationId ?? (object?)txCausationId ?? DBNull.Value);
        var id = await cmd.ExecuteScalarAsync(ct);
        return id is long value ? value : throw new InvalidOperationException(
            $"event append produced no row (dedup conflict with a different payload): {evt.GetType().Name}");
    }

    private sealed class EventTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction, long? causationEventId)
        : IEventTransaction
    {
        public NpgsqlConnection Connection { get; } = connection;
        public NpgsqlTransaction Transaction { get; } = transaction;
        public long? CausationId { get; } = causationEventId;

        public async Task CommitAsync(CancellationToken ct)
        {
            await Transaction.CommitAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    // ---- delivery side ---------------------------------------------------------

    public async Task<IReadOnlyList<ClaimedEvent>> ClaimAsync(
        IReadOnlyCollection<string> types, int batch, TimeSpan visibility, CancellationToken ct)
    {
        // Head-of-line per stream: never claim an event while an older unprocessed event
        // of the same stream exists; skip rows other instances already claimed.
        const string sql = """
            WITH candidates AS (
                SELECT e2.id FROM events e2
                WHERE e2.type = ANY(@types)
                  AND e2.processed_at IS NULL
                  AND (e2.claimed_until IS NULL OR e2.claimed_until <= now())
                  AND (e2.not_before IS NULL OR e2.not_before <= now())
                  AND NOT EXISTS (
                      SELECT 1 FROM events e3
                      WHERE e3.stream = e2.stream AND e3.id < e2.id
                        AND e3.type = ANY(@types) AND e3.processed_at IS NULL)
                ORDER BY e2.id
                LIMIT @batch
                FOR UPDATE OF e2 SKIP LOCKED
            )
            UPDATE events e
            SET claimed_until = now() + make_interval(secs => @visibility), attempts = e.attempts + 1
            FROM candidates c
            WHERE e.id = c.id
            RETURNING e.id, e.stream, e.type, e.payload, e.attempts,
                      e.workflow_id, e.run_id
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("types", types.ToArray());
        cmd.Parameters.AddWithValue("visibility", (int)visibility.TotalSeconds);
        cmd.Parameters.AddWithValue("batch", batch);

        var claimed = new List<ClaimedEvent>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var payload = reader.GetString(3);
            var evt = EventRegistry.Deserialize(
                reader.GetString(2),
                payload,
                reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.IsDBNull(6) ? null : reader.GetInt64(6));
            claimed.Add(new ClaimedEvent(reader.GetInt64(0), evt, reader.GetInt32(4)));
        }

        return claimed;
    }

    public async Task AckAsync(long id, CancellationToken ct)
    {
        const string sql = "UPDATE events SET processed_at = now(), claimed_until = NULL WHERE id = @id";
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeferAsync(long id, TimeSpan delay, CancellationToken ct)
    {
        // release the claim immediately and hold the event back with not_before:
        // the claim pre-incremented attempts, so the restore keeps a deferred Run from
        // burning the retry budget toward dead-letter (ADR-0010 amendment #106)
        const string sql = """
            UPDATE events
            SET claimed_until = NULL,
                not_before = now() + make_interval(secs => @seconds),
                attempts = GREATEST(attempts - 1, 0)
            WHERE id = @id AND processed_at IS NULL
            """;
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("seconds", delay.TotalSeconds);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> CancelPendingAsync(IEventTransaction tx, string streamKey, string typeName, CancellationToken ct)
    {
        // unclaimed only: a claimed event's handler may already be running — cancelling
        // under it would orphan its side effects (it settles normally instead).
        // Participates in the caller's transaction (the unwrapping contract above) — the
        // Orchestrator commits the cancel atomically with the run-row status change.
        const string sql = """
            UPDATE events
            SET processed_at = now(), claimed_until = NULL
            WHERE stream = @stream AND type = @type
              AND processed_at IS NULL
              AND (claimed_until IS NULL OR claimed_until <= now())
            """;
        var (conn, transaction) = Unwrap(tx);
        if (conn is null)
            throw new InvalidOperationException(
                "CancelPendingAsync requires an IEventTransaction owned by the event queue store");
        await using var cmd = new NpgsqlCommand(sql, conn, transaction);
        cmd.Parameters.AddWithValue("stream", streamKey);
        cmd.Parameters.AddWithValue("type", typeName);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task FailAsync(long id, string error, int maxAttempts, CancellationToken ct)
    {
        // exactly one of the two statements matches (attempts already counted at claim time):
        // over the budget → the event moves to dead-letter, under it → released for redelivery.
        const string sql = """
            WITH moved AS (
                DELETE FROM events
                WHERE id = @id AND attempts >= @maxAttempts
                RETURNING stream, type, payload, attempts, workflow_id, run_id
            ), released AS (
                UPDATE events SET claimed_until = NULL
                WHERE id = @id AND attempts < @maxAttempts
            )
            INSERT INTO dead_letter (
                stream, type, payload, attempts, last_error, workflow_id, run_id)
            SELECT stream, type, payload, attempts, @error, workflow_id, run_id
            FROM moved
            RETURNING id
            """;
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("error", error);
        cmd.Parameters.AddWithValue("maxAttempts", maxAttempts);
        var parked = await cmd.ExecuteScalarAsync(ct);

        if (parked is not null)
            _logger.LogError("event {id} moved to dead-letter after repeated failures", id);
    }

    public async Task PoisonAsync(long id, string error, CancellationToken ct)
    {
        const string sql = """
            WITH moved AS (
                DELETE FROM events
                WHERE id = @id
                RETURNING stream, type, payload, attempts, workflow_id, run_id
            )
            INSERT INTO dead_letter (
                stream, type, payload, attempts, last_error, workflow_id, run_id)
            SELECT stream, type, payload, attempts, @error, workflow_id, run_id
            FROM moved
            RETURNING id
            """;
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("error", error);
        var parked = await cmd.ExecuteScalarAsync(ct);

        if (parked is not null)
            _logger.LogError("event {id} poisoned straight to dead-letter: {error}", id, error);
    }

    // ---- read side ------------------------------------------------------------

    /// <summary>
    /// Already-recorded events of one type filtered by the run_id column, oldest first.
    /// Small volumes (one run's tool events), so the sequential scan needs no index yet.
    /// </summary>
    public async Task<IReadOnlyList<T>> ReadByRunIdAsync<T>(long runId, CancellationToken ct) where T : IEvent
    {
        const string sql = """
            SELECT type, payload, workflow_id, run_id FROM events
            WHERE type = @type AND run_id = @runId
            ORDER BY id
            """;
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("type", EventRegistry.TypeName(typeof(T)));
        cmd.Parameters.AddWithValue("runId", runId);

        var events = new List<T>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (EventRegistry.Deserialize(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.IsDBNull(3) ? null : reader.GetInt64(3)) is T typed)
                events.Add(typed);
        }

        return events;
    }

    public async Task<IReadOnlyList<DeadLetterEntry>> ListDeadLettersAsync(int limit, CancellationToken ct)
    {
        const string sql = """
            SELECT id, type, stream, attempts, last_error, dead_at
            FROM dead_letter ORDER BY id DESC LIMIT @limit
            """;
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("limit", limit);

        var entries = new List<DeadLetterEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            entries.Add(new DeadLetterEntry(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetDateTime(5)));
        }

        return entries;
    }

    public async Task<bool> ReplayDeadLetterAsync(long deadLetterId, CancellationToken ct)
    {
        const string sql = """
            WITH parked AS (
                DELETE FROM dead_letter WHERE id = @id
                RETURNING stream, type, payload, workflow_id, run_id
            )
            INSERT INTO events (
                stream, type, payload, workflow_id, run_id)
            SELECT stream, type, payload, workflow_id, run_id
            FROM parked
            RETURNING id
            """;
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", deadLetterId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }
}
