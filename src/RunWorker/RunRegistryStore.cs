using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using PiAgent.Events;
using PiAgent.Events.Delivery;

namespace PiAgent.RunWorker;

/// <summary>The workflow's Incus VM as the run registry records it (ADR-0010): the VM
/// name (keyed by the Workflow GUID) and the host daemon port the proxy device publishes.
/// Surviving worker restarts is the whole point — stop, inspect and reconnection read here.</summary>
public sealed record VmEntry(Guid WorkflowId, string Name, int Port);

/// <summary>
/// The run registry (docs/run-worker.md invariant 3), persisted in `run_container` (one
/// row per provisioned Run — the callback token, the container handle and the run's
/// lifetime) and `orch_vm` (one row per Workflow — the Incus VM's name and daemon port).
/// There is no in-memory copy: the callback surface, the consumer and the watchdog all
/// read here; rows with a null finished_at are the in-flight set.
/// </summary>
public sealed class RunRegistryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly NpgsqlDataSource _dataSource;
    public RunRegistryStore(IOptions<EventLogOptions> options)
    {
        _dataSource = NpgsqlDataSource.Create(options.Value.ConnectionString);
    }

    /// <summary>The provisioning fact: the run's container exists and carries the token.
    /// Called once per provisioned Run, inside the provisioning flow — a Run without its
    /// durable row cannot be recovered after a restart, so insert failures fail provisioning.</summary>
    public async Task InsertAsync(RunEntry entry, string containerId, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO run_container (run_id, container_id, callback_token, workflow_id, started_at)
            VALUES (@run, @container, @token, @workflow, @started)
            ON CONFLICT (run_id) DO NOTHING
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("run", entry.RunId);
        cmd.Parameters.AddWithValue("container", containerId);
        cmd.Parameters.AddWithValue("token", entry.Token);
        cmd.Parameters.AddWithValue("workflow", entry.WorkflowId);
        cmd.Parameters.AddWithValue("started", entry.StartedUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The Bridge egress auth fallback: when the in-memory cache misses (worker
    /// restart), the durable row re-admits the callback and re-warms the cache.</summary>
    public async Task<RunEntry?> GetByTokenAsync(string token, CancellationToken ct = default)
    {
        const string sql = """
            SELECT rc.run_id, rc.workflow_id, o.input, rc.container_id, rc.callback_token, rc.started_at
            FROM run_container rc
            JOIN orch_run o ON o.id = rc.run_id
            WHERE rc.callback_token = @token AND rc.finished_at IS NULL
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("token", token);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapEntry(reader) : null;
    }

    /// <summary>The in-flight rows — the recovery source for the worker's registry cache.</summary>
    public async Task<IReadOnlyList<RunEntry>> LoadUnfinishedAsync(CancellationToken ct = default)
    {
        const string sql = """
            SELECT rc.run_id, rc.workflow_id, o.input, rc.container_id, rc.callback_token, rc.started_at
            FROM run_container rc
            JOIN orch_run o ON o.id = rc.run_id
            WHERE rc.finished_at IS NULL
            ORDER BY rc.run_id
            """;
        var entries = new List<RunEntry>();
        await using var cmd = _dataSource.CreateCommand(sql);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            entries.Add(MapEntry(reader));
        return entries;
    }

    /// <summary>The in-flight run by id — the callback/stop path's entry lookup.
    /// Null when the run is settled or was never provisioned.</summary>
    public async Task<RunEntry?> GetAsync(long runId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT rc.run_id, rc.workflow_id, o.input, rc.container_id, rc.callback_token, rc.started_at
            FROM run_container rc
            JOIN orch_run o ON o.id = rc.run_id
            WHERE rc.run_id = @run AND rc.finished_at IS NULL
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("run", runId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapEntry(reader) : null;
    }

    /// <summary>Idempotent settle fact; rows are kept for diagnosability, never deleted.</summary>
    public async Task MarkFinishedAsync(long runId, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE run_container SET finished_at = now()
            WHERE run_id = @run AND finished_at IS NULL
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("run", runId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---- the workflow's Incus VM (ADR-0010; RunWorker:ProvisionMode=incus) ----

    /// <summary>The workflow's registered VM, null when the workflow has none yet.</summary>
    public async Task<VmEntry?> GetVmAsync(Guid workflowId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT workflow_id, vm_name, daemon_port FROM orch_vm WHERE workflow_id = @workflow
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("workflow", workflowId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapVmEntry(reader) : null;
    }

    /// <summary>Records (or re-records) the workflow's VM name and daemon port. Called by the
    /// VM provisioning flow — a crashed attempt before this point leaves no row, so the VM
    /// counts as an orphan at the next startup reap (the registry is the authority).</summary>
    public async Task UpsertVmAsync(VmEntry entry, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO orch_vm (workflow_id, vm_name, daemon_port, created_at)
            VALUES (@workflow, @name, @port, now())
            ON CONFLICT (workflow_id) DO UPDATE
            SET vm_name = EXCLUDED.vm_name, daemon_port = EXCLUDED.daemon_port
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("workflow", entry.WorkflowId);
        cmd.Parameters.AddWithValue("name", entry.Name);
        cmd.Parameters.AddWithValue("port", entry.Port);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Forgets the workflow's VM — called on destroy; absent row is fine.</summary>
    public async Task DeleteVmAsync(Guid workflowId, CancellationToken ct = default)
    {
        const string sql = "DELETE FROM orch_vm WHERE workflow_id = @workflow";
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("workflow", workflowId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Every registered VM — the registry side of the startup orphan reap.</summary>
    public async Task<IReadOnlyList<VmEntry>> ListVmsAsync(CancellationToken ct = default)
    {
        const string sql = "SELECT workflow_id, vm_name, daemon_port FROM orch_vm ORDER BY created_at";
        var entries = new List<VmEntry>();
        await using var cmd = _dataSource.CreateCommand(sql);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            entries.Add(MapVmEntry(reader));
        return entries;
    }

    /// <summary>The workflow that owns a VM for the item the `item_closed` event names.
    /// orch_workflow is unique per (owner, repo, item_number), so the join is deterministic.
    /// Null when the item has no workflow — a VM destroy has nothing to act on.</summary>
    public async Task<Guid?> FindVmWorkflowIdAsync(string owner, string repo, long itemNumber, CancellationToken ct = default)
    {
        const string sql = """
            SELECT v.workflow_id FROM orch_vm v
            JOIN orch_workflow w ON w.id = v.workflow_id
            WHERE w.owner = @owner AND w.repo = @repo AND w.item_number = @item
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("repo", repo);
        cmd.Parameters.AddWithValue("item", itemNumber);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? reader.GetGuid(0) : null;
    }

    /// <summary>Whether the workflow still has an in-flight run — the guard that keeps a
    /// workflow-close VM destroy from racing the stop of the workflow's active Run.</summary>
    public async Task<bool> HasUnfinishedRunsAsync(Guid workflowId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT EXISTS (SELECT 1 FROM run_container WHERE workflow_id = @workflow AND finished_at IS NULL)
            """;
        await using var cmd = _dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("workflow", workflowId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return reader.GetBoolean(0);
    }

    private static VmEntry MapVmEntry(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetInt32(2));

    private static RunEntry MapEntry(NpgsqlDataReader r)
    {
        var input = JsonSerializer.Deserialize<RunInput>(r.GetString(2), JsonOptions)!;
        return new RunEntry(
            r.GetInt64(0), r.GetGuid(1), input,
            // the container handle: the stored docker id addresses inspect/stop robustly
            // (the derived name would also work, the id is the stronger fact we hold)
            ContainerName: r.GetString(3),
            Token: r.GetString(4),
            StartedUtc: r.GetDateTime(5));
    }
}
