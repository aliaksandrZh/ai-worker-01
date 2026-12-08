using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Events.Postgres;
using PiAgent.Persistence;
using Testcontainers.PostgreSql;
using Xunit;

namespace PiAgent.Tests.Postgres;

/// <summary>
/// The EventLog contract against the real Postgres adapter — there is no second
/// (in-memory) implementation to keep in parity. One container per test assembly
/// (shared through the collection fixture); migrations apply once, tables truncate
/// between tests. Compiled into every test assembly that drives the log.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17").Build();

    public EventQueueStore Log { get; private set; } = null!;
    public NpgsqlDataSource DataSource { get; private set; } = null!;
    public IDbContextFactory<AppDbContext> ContextFactory { get; private set; } = null!;

    /// <summary>The container's real connection string — NpgsqlDataSource.ConnectionString
    /// masks the password, so stores building their own data source take this one.</summary>
    public string ConnectionString { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        ConnectionString = _container.GetConnectionString();
        DataSource = NpgsqlDataSource.Create(ConnectionString);
        Log = new EventQueueStore(
            Options.Create(new EventLogOptions { ConnectionString = _container.GetConnectionString() }),
            NullLogger<EventQueueStore>.Instance);
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;
        ContextFactory = new PooledDbContextFactory<AppDbContext>(options);
        await using var context = await ContextFactory.CreateDbContextAsync();
        await context.Database.MigrateAsync();
    }

    /// <summary>Reset all application tables between tests.</summary>
    public async Task ResetAsync(CancellationToken ct = default)
    {
        await using var cmd = DataSource.CreateCommand("""
            TRUNCATE TABLE
                events,
                dead_letter,
                publish_marker,
                run_container,
                orch_vm,
                orch_run,
                orch_workflow,
                repository
            RESTART IDENTITY CASCADE
            """);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SeedCorrelationAsync(long workflowId, long runId, CancellationToken ct = default)
    {
        await using (var workflow = DataSource.CreateCommand("""
            INSERT INTO orch_workflow (id, owner, repo, item_number, status)
            VALUES (@id, 'test', 'test', @number, 'working')
            ON CONFLICT (id) DO NOTHING
            """))
        {
            // the Workflow's id IS its GUID (ADR-0010): a deterministic test GUID per row
            workflow.Parameters.AddWithValue("id", TestWorkflowIds.For(workflowId));
            workflow.Parameters.AddWithValue("number", workflowId);
            await workflow.ExecuteNonQueryAsync(ct);
        }

        await using var run = DataSource.CreateCommand("""
            INSERT INTO orch_run (id, workflow_id, status, input)
            VALUES (@id, @workflow, 'scheduled', '{}'::jsonb)
            ON CONFLICT (id) DO NOTHING
            """);
        run.Parameters.AddWithValue("id", runId);
        run.Parameters.AddWithValue("workflow", TestWorkflowIds.For(workflowId));
        await run.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Every appended event, oldest first — the assertion view of the log.</summary>
    public async Task<IReadOnlyList<IEvent>> AppendedAsync(CancellationToken ct = default)
    {
        var appended = new List<IEvent>();
        await using var cmd = DataSource.CreateCommand(
            "SELECT type, payload, workflow_id, run_id FROM events ORDER BY id");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            appended.Add(EventRegistry.Deserialize(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3)));
        return appended;
    }

    /// <summary>Unprocessed events — the pending queue, as a consumer would see it.</summary>
    public async Task<int> PendingCountAsync(CancellationToken ct = default)
    {
        await using var cmd = DataSource.CreateCommand(
            "SELECT count(*) FROM events WHERE processed_at IS NULL");
        return (int)(long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    /// <summary>Release every claim now, so the next claim round sees them (the in-memory
    /// store's ExpireClaims, as SQL against the visibility column).</summary>
    public async Task ExpireClaimsAsync(CancellationToken ct = default)
    {
        await using var cmd = DataSource.CreateCommand(
            "UPDATE events SET claimed_until = NULL WHERE claimed_until IS NOT NULL");
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Passes every deferred event's <c>not_before</c> — the same clock jump the
    /// visibility expiry gets, for the defer primitive's tests.</summary>
    public async Task ExpireDefersAsync(CancellationToken ct = default)
    {
        await using var cmd = DataSource.CreateCommand(
            "UPDATE events SET not_before = NULL WHERE not_before IS NOT NULL");
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[CollectionDefinition("PostgresLog")]
public sealed class PostgresLogCollection : ICollectionFixture<PostgresFixture>;
