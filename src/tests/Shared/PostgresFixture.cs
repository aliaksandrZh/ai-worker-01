using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Reflection;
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
/// (shared through the collection fixture); schemas bootstrap once, tables truncate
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
            .UseNpgsql(ConnectionString, postgres => postgres.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName))
            .Options;
        ContextFactory = new PooledDbContextFactory<AppDbContext>(options);
        await using var context = await ContextFactory.CreateDbContextAsync();
        var migrations = context.GetService<IMigrationsAssembly>();
        var snapshot = migrations.ModelSnapshot?.Model
            ?? throw new InvalidOperationException("EF Core model snapshot is missing");
        snapshot = context.GetService<IModelRuntimeInitializer>().Initialize(snapshot);
        var current = context.GetService<IDesignTimeModel>().Model;
        var operations = context.GetService<IMigrationsModelDiffer>()
            .GetDifferences(snapshot.GetRelationalModel(), current.GetRelationalModel());
        if (operations.Count > 0)
        {
            var details = operations.Select(operation =>
            {
                var values = operation.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(property => property.PropertyType.IsPrimitive || property.PropertyType == typeof(string))
                    .Select(property => $"{property.Name}={property.GetValue(operation)}");
                return $"{operation.GetType().Name}({string.Join(", ", values)})";
            });
            throw new InvalidOperationException("Unexpected EF model differences: " + string.Join("; ", details));
        }
        await context.Database.MigrateAsync();
    }

    /// <summary>Clean slate for the next test: the log and, when its schema exists, the
    /// publisher markers. Orchestration tables are the orchestration tests' own business
    /// (their schema, their reset).</summary>
    public async Task ResetCoreAsync(CancellationToken ct = default)
    {
        await using var cmd = DataSource.CreateCommand("TRUNCATE events, dead_letter RESTART IDENTITY");
        await cmd.ExecuteNonQueryAsync(ct);

        await using var probe = DataSource.CreateCommand("SELECT to_regclass('publish_marker')::text");
        if (await probe.ExecuteScalarAsync(ct) is string { Length: > 0 })
        {
            await using var marker = DataSource.CreateCommand("TRUNCATE publish_marker RESTART IDENTITY");
            await marker.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task SeedCorrelationAsync(long workflowId, long taskId, long runId, CancellationToken ct = default)
    {
        await using (var workflow = DataSource.CreateCommand("""
            INSERT INTO orch_workflow (id, owner, repo, item_number, status)
            VALUES (@id, 'test', 'test', @id, 'active')
            ON CONFLICT (id) DO NOTHING
            """))
        {
            workflow.Parameters.AddWithValue("id", workflowId);
            await workflow.ExecuteNonQueryAsync(ct);
        }

        await using (var task = DataSource.CreateCommand("""
            INSERT INTO orch_task (id, workflow_id, seq, type, status)
            VALUES (@id, @workflow, @seq, 'test', 'queued')
            ON CONFLICT (id) DO NOTHING
            """))
        {
            task.Parameters.AddWithValue("id", taskId);
            task.Parameters.AddWithValue("workflow", workflowId);
            task.Parameters.AddWithValue("seq", (int)taskId);
            await task.ExecuteNonQueryAsync(ct);
        }

        await using var run = DataSource.CreateCommand("""
            INSERT INTO orch_run (id, task_id, status, input)
            VALUES (@id, @task, 'scheduled', '{}'::jsonb)
            ON CONFLICT (id) DO NOTHING
            """);
        run.Parameters.AddWithValue("id", runId);
        run.Parameters.AddWithValue("task", taskId);
        await run.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Every appended event, oldest first — the assertion view of the log.</summary>
    public async Task<IReadOnlyList<IEvent>> AppendedAsync(CancellationToken ct = default)
    {
        var appended = new List<IEvent>();
        await using var cmd = DataSource.CreateCommand(
            "SELECT type, payload, workflow_id, task_id, run_id FROM events ORDER BY id");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            appended.Add(EventRegistry.Deserialize(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4)));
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

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[CollectionDefinition("PostgresLog")]
public sealed class PostgresLogCollection : ICollectionFixture<PostgresFixture>;
