using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Events.Postgres;
using PiAgent.Orchestration.Consumers;
using PiAgent.Orchestration.State;
using PiAgent.Orchestration.State.Postgres;
using PiAgent.Persistence;
using PiAgent.Platform.Config;

namespace PiAgent.Orchestration;

public static class OrchestrationServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Orchestrator: state (Postgres, sharing the EventLog store's
    /// transactions), the core reactor, and its consumers under the single
    /// Workers:Orchestrator gate.
    /// </summary>
    public static IServiceCollection AddOrchestrator(this IServiceCollection services, IConfiguration configuration)
    {
        // the Orchestrator Settings group (ADR-0011): reload-aware, every key explicit —
        // a missing or invalid key is an explicit error naming `Orchestrator:Key`
        services.AddSettingsGroup<OrchestrationOptions>(
            configuration, OrchestrationOptions.SectionName, OrchestrationOptions.Validate);

        // the per-repository PR base branches are not settings (ADR-0011): the repository
        // registry lives in Postgres — read at wiring time into the options map
        services.AddOptions<OrchestrationOptions>().PostConfigure(o =>
            o.DefaultBranches = ReadDefaultBranches(configuration));

        services.AddOrchestrationState(configuration);

        services.AddSingleton<Orchestrator>();

        // the gate is a registration-time decision (WorkersOptions, ADR-0011): read once
        // here — a missing key fails naming Workers:Orchestrator:Enabled
        if (!configuration.ReadSettingsSection<WorkersOptions>(WorkersOptions.SectionName).Orchestrator.Enabled)
            return services;

        // concrete + interface registrations: the runner resolves the concrete consumer
        services.AddSingleton<OrchestratorInbound>();
        services.AddSingleton<OrchestratorRuns>();
        services.AddSingleton<OrchestratorAgent>();
        services.AddSingleton<IEventConsumer>(sp => sp.GetRequiredService<OrchestratorInbound>());
        services.AddSingleton<IEventConsumer>(sp => sp.GetRequiredService<OrchestratorRuns>());
        services.AddSingleton<IEventConsumer>(sp => sp.GetRequiredService<OrchestratorAgent>());

        services.AddHostedService<EventConsumerRunner<OrchestratorInbound>>();
        services.AddHostedService<EventConsumerRunner<OrchestratorRuns>>();
        services.AddHostedService<EventConsumerRunner<OrchestratorAgent>>();
        return services;
    }

    /// <summary>
    /// Per-repository PR base branches from the repository registry in Postgres (ADR-0011):
    /// the optional `default_branch` of each row, key "owner/name" — repositories without
    /// one (or unknown to the registry) fall back to OrchestrationOptions.DefaultBranchFallback.
    /// </summary>
    private static IReadOnlyDictionary<string, string> ReadDefaultBranches(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultDb")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultDb is not configured");
        var branches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var repo in RepositoryRegistry.Read(connectionString))
        {
            if (string.IsNullOrWhiteSpace(repo.Owner) || string.IsNullOrWhiteSpace(repo.Name))
                continue;
            if (!string.IsNullOrWhiteSpace(repo.DefaultBranch))
                branches[$"{repo.Owner}/{repo.Name}"] = repo.DefaultBranch;
        }

        return branches;
    }

    private static void AddOrchestrationState(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultDb")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultDb is not configured");

        services.AddSingleton(new NpgsqlDataSourceBuilder(connectionString).Build());
        services.AddSingleton(sp => new PostgresOrchestrationState(
            sp.GetRequiredService<NpgsqlDataSource>(),
            sp.GetRequiredService<EventQueueStore>()));
        services.AddSingleton<IOrchestrationState>(sp => sp.GetRequiredService<PostgresOrchestrationState>());
    }
}
