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
                    context.SaveChangesAsync,
                    transaction.CommitAsync);

                logger.LogDebug("orchestration unit of work started");
                return new PgUnitOfWork(context, transaction, events);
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
        IDbContextTransaction transaction,
        IEventTransaction events) : IOrchestrationUnitOfWork
    {
        public IEventTransaction Events { get; } = events;
        public AppDbContext Context { get; } = context;

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await context.DisposeAsync();
        }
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
        var workflow = await context.Workflows.FirstOrDefaultAsync(
            x => x.Owner == item.Owner && x.Repo == item.Repo && x.ItemNumber == item.Number,
            ct);

        if (workflow is null)
        {
            workflow = new WorkflowEntity
            {
                Owner = item.Owner,
                Repo = item.Repo,
                ItemNumber = item.Number,
                Status = WorkflowStatuses.Active,
            };
            context.Workflows.Add(workflow);
            await context.SaveChangesAsync(ct);
        }

        return ToRow(workflow);
    }

    public async Task<WorkflowRow> GetWorkflowAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var workflow = await GetContext(uow).Workflows.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == workflowId, ct);
        return workflow is null
            ? throw new InvalidOperationException($"workflow {workflowId} not found")
            : ToRow(workflow);
    }

    public async Task SetWorkflowStatusAsync(long workflowId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var workflow = await GetContext(uow).Workflows.SingleAsync(x => x.Id == workflowId, ct);
        workflow.Status = status;
        await GetContext(uow).SaveChangesAsync(ct);
    }

    public async Task SetWorkflowPlanAsync(long workflowId, bool approved, long planCommentId, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var workflow = await GetContext(uow).Workflows.SingleAsync(x => x.Id == workflowId, ct);
        workflow.PlanApproved = approved;
        await GetContext(uow).SaveChangesAsync(ct);
    }

    public async Task SetWorkflowNodeAsync(long workflowId, string nodeId, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var workflow = await GetContext(uow).Workflows.SingleAsync(x => x.Id == workflowId, ct);
        workflow.NodeId = nodeId;
        await GetContext(uow).SaveChangesAsync(ct);
    }

    public async Task SetWorkflowPointersAsync(long workflowId, string? agentBranch, string? headSha, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        if (agentBranch is null && headSha is null)
            return;

        var workflow = await GetContext(uow).Workflows.SingleAsync(x => x.Id == workflowId, ct);
        workflow.AgentBranch = agentBranch ?? workflow.AgentBranch;
        workflow.HeadSha = headSha ?? workflow.HeadSha;
        await GetContext(uow).SaveChangesAsync(ct);
    }

    public async Task SetWorkflowHeadPrNumberAsync(long workflowId, long prNumber, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var workflow = await GetContext(uow).Workflows.SingleAsync(x => x.Id == workflowId, ct);
        workflow.HeadPrNumber = prNumber;
        await GetContext(uow).SaveChangesAsync(ct);
    }

    public async Task IncrementReviewRoundsAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var workflow = await GetContext(uow).Workflows.SingleAsync(x => x.Id == workflowId, ct);
        workflow.ReviewRounds++;
        await GetContext(uow).SaveChangesAsync(ct);
    }

    public async Task<long> CreateTaskAsync(long workflowId, string type, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var context = GetContext(uow);
        var nextSequence = (await context.Tasks
            .Where(x => x.WorkflowId == workflowId)
            .Select(x => (int?)x.Seq)
            .MaxAsync(ct) ?? 0) + 1;

        var task = new TaskEntity
        {
            WorkflowId = workflowId,
            Seq = nextSequence,
            Type = type,
            Status = TaskStatuses.Queued,
        };
        context.Tasks.Add(task);
        await context.SaveChangesAsync(ct);
        return task.Id;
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

    public async Task SetTaskStatusAsync(long taskId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var task = await GetContext(uow).Tasks.SingleAsync(x => x.Id == taskId, ct);
        task.Status = status;
        await GetContext(uow).SaveChangesAsync(ct);
    }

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

    public async Task SetRunStatusAsync(long runId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var run = await GetContext(uow).Runs.SingleAsync(x => x.Id == runId, ct);
        run.Status = status;
        await GetContext(uow).SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<RunRow>> ListRunsAsync(long taskId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        var runs = await GetContext(uow).Runs.AsNoTracking()
            .Where(x => x.TaskId == taskId && x.Status == status)
            .OrderBy(x => x.Id)
            .ToListAsync(ct);
        return runs.Select(ToRow).ToList();
    }
}
