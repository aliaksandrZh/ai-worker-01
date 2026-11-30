using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using PiAgent.Events;
using PiAgent.Events.Delivery;

namespace PiAgent.RunWorker;

/// <summary>
/// The run registry (docs/run-worker.md invariant 3), persisted in `run_container`: one
/// row per provisioned Run — the callback token, the container handle and the run's
/// lifetime. There is no in-memory copy: the callback surface, the consumer and the
/// watchdog all read here; rows with a null finished_at are the in-flight set.
/// </summary>
public sealed class RunRegistryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger<RunRegistryStore> _logger;

    public RunRegistryStore(IOptions<EventLogOptions> options, ILogger<RunRegistryStore> logger)
    {
        _dataSource = NpgsqlDataSource.Create(options.Value.ConnectionString);
        _logger = logger;
    }

    /// <summary>Idempotent bootstrap DDL. The FK target `orch_run` is the Orchestrator
    /// module's table — its store bootstraps first (SchemaBootstrap order in the app host).
    /// A row is never deleted: finished_at marks the run settled, null keeps it in flight.</summary>
    private static RunEntry MapEntry(NpgsqlDataReader r)
    {
        var input = JsonSerializer.Deserialize<RunInput>(r.GetString(3), JsonOptions)!;
        return new RunEntry(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), input,
            // the container handle: the stored docker id addresses inspect/stop robustly
            // (the derived name would also work, the id is the stronger fact we hold)
            ContainerName: r.GetString(4),
            Token: r.GetString(5),
            StartedUtc: r.GetDateTime(6));
    }
}
