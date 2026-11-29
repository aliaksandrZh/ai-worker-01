using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Persistence;
using PiAgent.Persistence.Entities;

namespace PiAgent.RunWorker;

/// <summary>
/// The run registry (docs/run-worker.md invariant 3), persisted in `run_container`: one
/// row per provisioned Run — the callback token, the container handle and the run's
/// lifetime. There is no in-memory copy: the callback surface, the consumer and the
/// watchdog all read here; rows with a null finished_at are the in-flight set.
/// </summary>
public sealed class RunRegistryStore(
    IDbContextFactory<AppDbContext> contextFactory,
    ILogger<RunRegistryStore> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The provisioning fact: the run's container exists and carries the token.
    /// ON CONFLICT preserves the existing idempotent insert behavior.</summary>
    public async Task InsertAsync(RunEntry entry, string containerId, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO run_container (run_id, container_id, callback_token, workflow_id, started_at)
            VALUES ({entry.RunId}, {containerId}, {entry.Token}, {entry.WorkflowId}, {entry.StartedUtc})
            ON CONFLICT (run_id) DO NOTHING
            """, ct);
        logger.LogDebug("run container registry row ensured for run {RunId}", entry.RunId);
    }

    /// <summary>The Bridge egress auth fallback: when the in-memory cache misses (worker
    /// restart), the durable row re-admits the callback and re-warms the cache.</summary>
    public async Task<RunEntry?> GetByTokenAsync(string token, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var row = await (
            from container in context.RunContainers.AsNoTracking()
            join run in context.Runs.AsNoTracking() on container.RunId equals run.Id
            where container.CallbackToken == token && container.FinishedAt == null
            select new { Container = container, Run = run })
            .FirstOrDefaultAsync(ct);

        return row is null ? null : MapEntry(row.Container, row.Run);
    }

    /// <summary>The in-flight rows — the recovery source for the worker's registry cache.</summary>
    public async Task<IReadOnlyList<RunEntry>> LoadUnfinishedAsync(CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var rows = await (
            from container in context.RunContainers.AsNoTracking()
            join run in context.Runs.AsNoTracking() on container.RunId equals run.Id
            where container.FinishedAt == null
            orderby container.RunId
            select new { Container = container, Run = run })
            .ToListAsync(ct);

        return rows.Select(row => MapEntry(row.Container, row.Run)).ToList();
    }

    /// <summary>The in-flight run by id — the callback/stop path's entry lookup.
    /// Null when the run is settled or was never provisioned.</summary>
    public async Task<RunEntry?> GetAsync(long runId, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var row = await (
            from container in context.RunContainers.AsNoTracking()
            join run in context.Runs.AsNoTracking() on container.RunId equals run.Id
            where container.RunId == runId && container.FinishedAt == null
            select new { Container = container, Run = run })
            .FirstOrDefaultAsync(ct);

        return row is null ? null : MapEntry(row.Container, row.Run);
    }

    /// <summary>Idempotent settle fact; rows are kept for diagnosability, never deleted.</summary>
    public async Task MarkFinishedAsync(long runId, CancellationToken ct = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var finishedAt = DateTime.UtcNow;
        await context.RunContainers
            .Where(x => x.RunId == runId && x.FinishedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.FinishedAt, finishedAt), ct);
    }

    private static RunEntry MapEntry(RunContainerEntity container, RunEntity run)
    {
        var input = JsonSerializer.Deserialize<RunInput>(run.Input, JsonOptions)!;
        return new RunEntry(
            run.Id,
            run.TaskId,
            container.WorkflowId,
            input,
            // the container handle: the stored docker id addresses inspect/stop robustly
            // (the derived name would also work, the id is the stronger fact we hold)
            ContainerName: container.ContainerId,
            Token: container.CallbackToken,
            StartedUtc: container.StartedAt);
    }
}
