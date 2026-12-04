using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PiAgent.Events;
using PiAgent.Events.Postgres;
using PiAgent.Persistence;

namespace PiAgent.Orchestration.State.Postgres;

/// <summary>
/// Orchestration state in Postgres (raw SQL, snake_case). Shares the unit-of-work
/// transaction with the EventLog store so a state change and its announcing events
/// commit atomically.
/// </summary>
public sealed class PostgresOrchestrationState : IOrchestrationState
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly NpgsqlDataSource _dataSource;
    private readonly EventQueueStore _eventStore;

    public PostgresOrchestrationState(NpgsqlDataSource dataSource, EventQueueStore eventStore)
    {
        _dataSource = dataSource;
        _eventStore = eventStore;
    }

    public IOrchestrationUnitOfWorkFactory Factory => _factory ??= new PgFactory(this);

    private IOrchestrationUnitOfWorkFactory? _factory;

    private sealed class PgFactory(PostgresOrchestrationState owner) : IOrchestrationUnitOfWorkFactory
    {
        public async Task<IOrchestrationUnitOfWork> BeginAsync(long? causationEventId, CancellationToken ct)
        {
            var conn = await owner._dataSource.OpenConnectionAsync(ct);
            var tx = await conn.BeginTransactionAsync(ct);
            return new PgUnitOfWork(owner._eventStore.WrapTransaction(conn, tx, causationEventId), conn, tx);
        }
    }

    private sealed class PgUnitOfWork(IEventTransaction events, NpgsqlConnection connection, NpgsqlTransaction transaction)
        : IOrchestrationUnitOfWork
    {
        public IEventTransaction Events { get; } = events;
        public NpgsqlConnection Connection { get; } = connection;
        public NpgsqlTransaction Transaction { get; } = transaction;

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private async Task<T> QueryRequiredAsync<T>(IOrchestrationUnitOfWork uow, string sql, Action<NpgsqlParameterCollection> bind,
        Func<NpgsqlDataReader, T> map, string missing, CancellationToken ct)
    {
        var connection = ((PgUnitOfWork)uow).Connection;
        await using var cmd = new NpgsqlCommand(sql, connection, ((PgUnitOfWork)uow).Transaction);
        bind(cmd.Parameters);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? map(reader)
            : throw new InvalidOperationException(missing);
    }

    private async Task<T?> QueryOptionalAsync<T>(IOrchestrationUnitOfWork uow, string sql, Action<NpgsqlParameterCollection> bind,
        Func<NpgsqlDataReader, T> map, CancellationToken ct) where T : class
    {
        var connection = ((PgUnitOfWork)uow).Connection;
        await using var cmd = new NpgsqlCommand(sql, connection, ((PgUnitOfWork)uow).Transaction);
        bind(cmd.Parameters);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? map(reader) : null;
    }

    private async Task ExecAsync(IOrchestrationUnitOfWork uow, string sql, Action<NpgsqlParameterCollection> bind, CancellationToken ct)
    {
        var connection = ((PgUnitOfWork)uow).Connection;
        await using var cmd = new NpgsqlCommand(sql, connection, ((PgUnitOfWork)uow).Transaction);
        bind(cmd.Parameters);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static WorkflowRow MapWorkflow(NpgsqlDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3),
        r.GetString(4),
        r.IsDBNull(5) ? null : r.GetString(5),
        r.IsDBNull(6) ? null : r.GetString(6),
        r.IsDBNull(7) ? null : r.GetInt64(7));

    private const string WorkflowColumns = "id, owner, repo, item_number, status, agent_branch, head_sha, head_pr_number";

    public Task<WorkflowRow?> FindWorkflowAsync(ItemRef item, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        QueryOptionalAsync(uow,
            $"SELECT {WorkflowColumns} FROM orch_workflow WHERE owner = @owner AND repo = @repo AND item_number = @number",
            p =>
            {
                p.AddWithValue("owner", item.Owner);
                p.AddWithValue("repo", item.Repo);
                p.AddWithValue("number", item.Number);
            },
            MapWorkflow, ct);

    public Task<WorkflowRow?> FindWorkflowByPrNumberAsync(string owner, string repo, long prNumber, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        QueryOptionalAsync(uow,
            $"SELECT {WorkflowColumns} FROM orch_workflow WHERE owner = @owner AND repo = @repo AND head_pr_number = @pr",
            p =>
            {
                p.AddWithValue("owner", owner);
                p.AddWithValue("repo", repo);
                p.AddWithValue("pr", prNumber);
            },
            MapWorkflow, ct);

    public Task<WorkflowRow> GetOrCreateWorkflowAsync(ItemRef item, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        QueryRequiredAsync(uow, $"""
            INSERT INTO orch_workflow (owner, repo, item_number, status)
            VALUES (@owner, @repo, @number, '{WorkflowStatuses.Working}')
            ON CONFLICT (owner, repo, item_number) DO UPDATE SET owner = EXCLUDED.owner
            RETURNING {WorkflowColumns}
            """,
            p =>
            {
                p.AddWithValue("owner", item.Owner);
                p.AddWithValue("repo", item.Repo);
                p.AddWithValue("number", item.Number);
            },
            MapWorkflow, "workflow insert returned no row", ct);

    public Task<WorkflowRow> GetWorkflowAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        QueryRequiredAsync(uow,
            $"SELECT {WorkflowColumns} FROM orch_workflow WHERE id = @id",
            p => p.AddWithValue("id", workflowId), MapWorkflow, $"workflow {workflowId} not found", ct);

    public Task SetWorkflowStatusAsync(long workflowId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        ExecAsync(uow, "UPDATE orch_workflow SET status = @status WHERE id = @id",
            p =>
            {
                p.AddWithValue("status", status);
                p.AddWithValue("id", workflowId);
            }, ct);

    public Task SetWorkflowPointersAsync(long workflowId, string? agentBranch, string? headSha, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        // pointers are facts of the current revision: non-null overwrites, null preserves
        ExecAsync(uow, """
            UPDATE orch_workflow
            SET agent_branch = COALESCE(@agent_branch, agent_branch),
                head_sha     = COALESCE(@head_sha, head_sha)
            WHERE id = @id
            """,
            p =>
            {
                p.AddWithValue("agent_branch", (object?)agentBranch ?? DBNull.Value);
                p.AddWithValue("head_sha", (object?)headSha ?? DBNull.Value);
                p.AddWithValue("id", workflowId);
            }, ct);

    public Task SetWorkflowHeadPrNumberAsync(long workflowId, long prNumber, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        // the workflow's current head pull request (the agent's pr_reported report, T3)
        ExecAsync(uow, "UPDATE orch_workflow SET head_pr_number = @pr WHERE id = @id",
            p =>
            {
                p.AddWithValue("pr", prNumber);
                p.AddWithValue("id", workflowId);
            }, ct);

    public async Task<long> CreateRunAsync(long workflowId, RunInput input, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var connection = ((PgUnitOfWork)uow).Connection;
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO orch_run (workflow_id, status, input)
            VALUES (@workflow, 'scheduled', @input::jsonb)
            RETURNING id
            """, connection, ((PgUnitOfWork)uow).Transaction);
        cmd.Parameters.AddWithValue("workflow", workflowId);
        cmd.Parameters.AddWithValue("input", JsonSerializer.Serialize(input, JsonOptions));
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static RunRow MapRun(NpgsqlDataReader r) => new(
        r.GetInt64(0), r.GetInt64(1), r.GetString(2),
        JsonSerializer.Deserialize<RunInput>(r.GetString(3), JsonOptions)!);

    private const string RunColumns = "id, workflow_id, status, input";

    public Task<RunRow> GetRunAsync(long runId, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        QueryRequiredAsync(uow, $"SELECT {RunColumns} FROM orch_run WHERE id = @id",
            p => p.AddWithValue("id", runId), MapRun, $"run {runId} not found", ct);

    public Task<RunRow?> GetActiveRunAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        QueryOptionalAsync(uow,
            $"SELECT {RunColumns} FROM orch_run WHERE workflow_id = @workflow AND status = ANY(@active) ORDER BY id LIMIT 1",
            p =>
            {
                p.AddWithValue("workflow", workflowId);
                p.AddWithValue("active", ActiveRunStatuses.Values);
            },
            MapRun, ct);

    public Task<RunRow?> GetLatestRunAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        QueryOptionalAsync(uow,
            $"SELECT {RunColumns} FROM orch_run WHERE workflow_id = @workflow ORDER BY id DESC LIMIT 1",
            p => p.AddWithValue("workflow", workflowId), MapRun, ct);

    public Task SetRunStatusAsync(long runId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        ExecAsync(uow, "UPDATE orch_run SET status = @status WHERE id = @id",
            p =>
            {
                p.AddWithValue("status", status);
                p.AddWithValue("id", runId);
            }, ct);

    public async Task<IReadOnlyList<RunRow>> ListRunsAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var connection = ((PgUnitOfWork)uow).Connection;
        await using var cmd = new NpgsqlCommand(
            $"SELECT {RunColumns} FROM orch_run WHERE workflow_id = @workflow ORDER BY id",
            connection, ((PgUnitOfWork)uow).Transaction);
        cmd.Parameters.AddWithValue("workflow", workflowId);

        var runs = new List<RunRow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            runs.Add(MapRun(reader));
        return runs;
    }

    public async Task<string?> FindDefaultBranchAsync(string owner, string repo, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var connection = ((PgUnitOfWork)uow).Connection;
        await using var cmd = new NpgsqlCommand(
            """
            SELECT nullif(trim(default_branch), '') FROM orch_repository
            WHERE lower(owner) = lower(@owner) AND lower(name) = lower(@name)
            """,
            connection, ((PgUnitOfWork)uow).Transaction);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("name", repo);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && !reader.IsDBNull(0) ? reader.GetString(0) : null;
    }
}
