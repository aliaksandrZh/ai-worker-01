using Microsoft.Extensions.Logging.Abstractions;
using PiAgent.RunWorker;
using PiAgent.Tests.Postgres;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// Schema helper for the worker's durable registry in tests: a minimal `orch_run`
/// (FK target) and the `run_container` table from the real store DDL. One container
/// per test assembly, so these tables live only in the RunWorker.Tests database.
/// </summary>
internal static class RunContainerSchema
{
    public static RunRegistryStore Store(PostgresFixture fx) =>
        new(fx.ContextFactory, NullLogger<RunRegistryStore>.Instance);

    /// <summary>Clean slate between tests: event rows, registry rows, and orchestration parents.</summary>
    public static async Task ResetAsync(PostgresFixture fx, CancellationToken ct = default)
    {
        // one statement: Postgres blocks truncating the FK-referenced orch_run alone
        await Exec(fx, "TRUNCATE events, dead_letter, run_container, orch_run, orch_task, orch_workflow RESTART IDENTITY", ct);
        await SeedRunAsync(fx, runId: 7, taskId: 3, ct: ct);
    }

    /// <summary>The FK parent every provisioned run needs. `input` is the RunInput JSON
    /// the Orchestrator would have written — the registry reads it back on recovery.</summary>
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

    // a full-shape RunInput: the record's required members make "{}" deserialize as an error,
    // and tests that do not care about the input still exercise the read-back path
    private const string DefaultInput = """
        {"owner":"o","repo":"r","itemNumber":1,"prNumber":null,"command":"/plan","planCommentId":0,"profile":"planner","agentBranch":null,"defaultBranch":"main","reviewHeadSha":null,"sessionId":null}
        """;

    private static async Task Exec(PostgresFixture fx, string sql, CancellationToken ct)
    {
        await using var cmd = fx.DataSource.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
