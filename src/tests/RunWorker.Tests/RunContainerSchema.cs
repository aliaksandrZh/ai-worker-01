using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PiAgent.Events.Delivery;
using PiAgent.RunWorker;
using PiAgent.Tests.Postgres;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// Test-data helper for the worker's durable registry. The shared PostgreSQL fixture
/// creates the schema from the central EF Core migration.
/// </summary>
internal static class RunContainerSchema
{
    public static RunRegistryStore Store(PostgresFixture fx) => new(
        Options.Create(new EventLogOptions { ConnectionString = fx.ConnectionString }),
        NullLogger<RunRegistryStore>.Instance);

    /// <summary>Clean slate between tests: event rows, registry rows, and orchestration parents.</summary>
    public static async Task ResetAsync(PostgresFixture fx, CancellationToken ct = default)
    {
        await Exec(fx, "TRUNCATE events, dead_letter, run_container, orch_run, orch_task, orch_workflow RESTART IDENTITY", ct);
        await SeedRunAsync(fx, runId: 7, taskId: 3, ct: ct);
    }

    /// <summary>The FK parent every provisioned run needs. The registry reads its input back on recovery.</summary>
    public static async Task SeedRunAsync(PostgresFixture fx, long runId, long taskId, string input = DefaultInput, CancellationToken ct = default)
    {
        await fx.SeedCorrelationAsync(2, taskId, runId, ct);
        await using var cmd = fx.DataSource.CreateCommand("""
            UPDATE orch_run
            SET task_id = @task, status = 'scheduled', input = @input::jsonb
            WHERE id = @id
            """);
        cmd.Parameters.AddWithValue("id", runId);
        cmd.Parameters.AddWithValue("task", taskId);
        cmd.Parameters.AddWithValue("input", input);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private const string DefaultInput = """
        {"owner":"o","repo":"r","itemNumber":1,"prNumber":null,"command":"/plan","planCommentId":0,"profile":"planner","agentBranch":null,"defaultBranch":"main","reviewHeadSha":null,"sessionId":null}
        """;

    private static async Task Exec(PostgresFixture fx, string sql, CancellationToken ct)
    {
        await using var cmd = fx.DataSource.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
