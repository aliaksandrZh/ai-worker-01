using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using PiAgent.Events;
using PiAgent.Events.Postgres;
using PiAgent.Orchestration.State;
using PiAgent.Persistence;
using PiAgent.Persistence.Entities;

namespace PiAgent.Orchestration.State.Postgres;

/// <summary>
/// Orchestration state backed by EF Core. Each reaction shares its DbContext transaction
/// with the EventLog so state changes and the events announcing them commit atomically.
/// </summary>
public sealed class PostgresOrchestrationState(
    IDbContextFactory<AppDbContext> contextFactory,
    EventQueueStore eventStore,
    ILogger<PostgresOrchestrationState> logger) : IOrchestrationState
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public IOrchestrationUnitOfWorkFactory Factory => _factory ??= new PgFactory(contextFactory, eventStore, logger);

    private IOrchestrationUnitOfWorkFactory? _factory;

    private sealed class PgFactory(
        IDbContextFactory<AppDbContext> contextFactory,
        EventQueueStore eventStore,
        ILogger<PostgresOrchestrationState> logger) : IOrchestrationUnitOfWorkFactory
    {
        public async Task<IOrchestrationUnitOfWork> BeginAsync(long? causationEventId, CancellationToken ct)
        {
            var context = await contextFactory.CreateDbContextAsync(ct);
            try
            {
                var transaction = await context.Database.BeginTransactionAsync(ct);
                var connection = (NpgsqlConnection)context.Database.GetDbConnection();
                var npgsqlTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();
                var events = eventStore.WrapTransaction(
                    connection,
                    npgsqlTransaction,
                    causationEventId,
                    async token => { await context.SaveChangesAsync(token); },
                    transaction.CommitAsync);

                logger.LogDebug("orchestration unit of work started");
                return new PgUnitOfWork(context, events);
            }
            catch
            {
                await context.DisposeAsync();
                throw;
            }
        }
    }

    private sealed class PgUnitOfWork(
        AppDbContext context,
        IEventTransaction events) : IOrchestrationUnitOfWork
    {
        public IEventTransaction Events { get; } = events;
        public AppDbContext Context { get; } = context;

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private static AppDbContext GetContext(IOrchestrationUnitOfWork uow) => ((PgUnitOfWork)uow).Context;

    private static WorkflowRow ToRow(WorkflowEntity workflow) => new(
        workflow.Id,
        workflow.Owner,
        workflow.Repo,
        workflow.ItemNumber,
        workflow.Status,
        workflow.NodeId,
        workflow.PlanApproved,
        workflow.ReviewRounds,
        workflow.AgentBranch,
        workflow.HeadSha,
        workflow.HeadPrNumber);

    private static TaskRow ToRow(TaskEntity task) => new(
        task.Id,
        task.WorkflowId,
        task.Seq,
        task.Type,
        task.Status);

    private static RunRow ToRow(RunEntity run) => new(
        run.Id,
        run.TaskId,
        run.Status,
        JsonSerializer.Deserialize<RunInput>(run.Input, JsonOptions)!);

    public async Task<WorkflowRow?> FindWorkflowAsync(ItemRef item, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var workflow = await GetContext(uow).Workflows
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.Owner == item.Owner && x.Repo == item.Repo && x.ItemNumber == item.Number,
                ct);
        return workflow is null ? null : ToRow(workflow);
    }

    public async Task<WorkflowRow> GetOrCreateWorkflowAsync(ItemRef item, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var context = GetContext(uow);
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)context.Database.CurrentTransaction!.GetDbTransaction();
        await using var command = new NpgsqlCommand("""
            INSERT INTO orch_workflow (owner, repo, item_number, status)
            VALUES (@owner, @repo, @number, 'active')
            ON CONFLICT (owner, repo, item_number) DO UPDATE SET owner = EXCLUDED.owner
            RETURNING id, owner, repo, item_number, status, node_id, plan_approved, review_rounds,
                      agent_branch, head_sha, head_pr_number
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", item.Owner);
        command.Parameters.AddWithValue("repo", item.Repo);
        command.Parameters.AddWithValue("number", item.Number);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("workflow insert returned no row");

        return new WorkflowRow(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetBoolean(6),
            reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetInt64(10));
    }

    public async Task<WorkflowRow> GetWorkflowAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var workflow = await GetContext(uow).Workflows.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == workflowId, ct);
        return workflow is null
            ? throw new InvalidOperationException($"workflow {workflowId} not found")
            : ToRow(workflow);
    }

    public Task SetWorkflowStatusAsync(long workflowId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        GetContext(uow).Workflows
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, status), ct);

    public Task SetWorkflowPlanAsync(long workflowId, bool approved, long planCommentId, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        GetContext(uow).Workflows
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.PlanApproved, approved), ct);

    public Task SetWorkflowNodeAsync(long workflowId, string nodeId, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        GetContext(uow).Workflows
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.NodeId, nodeId), ct);

    public async Task SetWorkflowPointersAsync(long workflowId, string? agentBranch, string? headSha, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        if (agentBranch is null && headSha is null)
            return;

        await GetContext(uow).Workflows
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.AgentBranch, x => agentBranch ?? x.AgentBranch)
                .SetProperty(x => x.HeadSha, x => headSha ?? x.HeadSha), ct);
    }

    public Task SetWorkflowHeadPrNumberAsync(long workflowId, long prNumber, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        GetContext(uow).Workflows
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.HeadPrNumber, prNumber), ct);

    public Task IncrementReviewRoundsAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        GetContext(uow).Workflows
            .Where(x => x.Id == workflowId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.ReviewRounds, x => x.ReviewRounds + 1), ct);

    public async Task<long> CreateTaskAsync(long workflowId, string type, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var context = GetContext(uow);
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)context.Database.CurrentTransaction!.GetDbTransaction();
        await using var command = new NpgsqlCommand("""
            INSERT INTO orch_task (workflow_id, seq, type, status)
            VALUES (@workflow, (SELECT COALESCE(MAX(seq), 0) + 1 FROM orch_task WHERE workflow_id = @workflow), @type, 'queued')
            RETURNING id
            """, connection, transaction);
        command.Parameters.AddWithValue("workflow", workflowId);
        command.Parameters.AddWithValue("type", type);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<TaskRow?> GetActiveTaskAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var task = await GetContext(uow).Tasks.AsNoTracking()
            .Where(x => x.WorkflowId == workflowId
                && (x.Status == TaskStatuses.Queued
                    || x.Status == TaskStatuses.Processing
                    || x.Status == TaskStatuses.WaitingForHuman))
            .OrderBy(x => x.Id)
            .FirstOrDefaultAsync(ct);
        return task is null ? null : ToRow(task);
    }

    public async Task<TaskRow> GetTaskAsync(long taskId, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var task = await GetContext(uow).Tasks.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == taskId, ct);
        return task is null
            ? throw new InvalidOperationException($"task {taskId} not found")
            : ToRow(task);
    }

    public Task SetTaskStatusAsync(long taskId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        GetContext(uow).Tasks
            .Where(x => x.Id == taskId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, status), ct);

    public Task<int> CountTasksAsync(long workflowId, string type, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        GetContext(uow).Tasks.CountAsync(x => x.WorkflowId == workflowId && x.Type == type, ct);

    public async Task<long> CreateRunAsync(long taskId, RunInput input, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var run = new RunEntity
        {
            TaskId = taskId,
            Status = RunStatuses.Scheduled,
            Input = JsonSerializer.Serialize(input, JsonOptions),
        };
        var context = GetContext(uow);
        context.Runs.Add(run);
        await context.SaveChangesAsync(ct);
        return run.Id;
    }

    public async Task<RunRow> GetRunAsync(long runId, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var run = await GetContext(uow).Runs.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == runId, ct);
        return run is null
            ? throw new InvalidOperationException($"run {runId} not found")
            : ToRow(run);
    }

    public Task SetRunStatusAsync(long runId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        GetContext(uow).Runs
            .Where(x => x.Id == runId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, status), ct);

    public async Task<IReadOnlyList<RunRow>> ListRunsAsync(long taskId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var runs = await GetContext(uow).Runs.AsNoTracking()
            .Where(x => x.TaskId == taskId && x.Status == status)
            .OrderBy(x => x.Id)
            .ToListAsync(ct);
        return runs.Select(ToRow).ToList();
    }
}
