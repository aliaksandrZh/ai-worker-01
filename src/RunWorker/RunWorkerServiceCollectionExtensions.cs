using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Platform.Config;
using PiAgent.Platform.Http;
using PiAgent.RunWorker.Docker;
using PiAgent.RunWorker.Incus;

namespace PiAgent.RunWorker;

public static class RunWorkerServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Run Worker: docker provisioning, the run registry, the consumer
    /// (Workers:RunWorker gate), the watchdog, and the Bridge egress endpoint.
    /// </summary>
    public static IServiceCollection AddRunWorker(this IServiceCollection services, IConfiguration configuration)
    {
        // the machine-plane knobs stay on the plain configuration bind (ADR-0011: the host
        // bind sources, the CI stub levers and the callback port mirror live in env)
        services.AddOptions<RunWorkerEnvOptions>().Bind(configuration.GetSection(RunWorkerOptions.SectionName));
        // the Settings group (ADR-0011): reload-aware, no defaults — a missing or invalid key
        // errors naming RunWorker:<Key> when the group is first read (startup for the
        // startup-read consumers)
        services.AddSettingsGroup<RunWorkerOptions>(
            configuration, RunWorkerOptions.SectionName, RunWorkerOptions.Validate);
        // the Runtime Bridge's Settings group (ticket #132): the container's operational
        // settings, injected into agent containers as env — no defaults, validated on first
        // read (the consumer reads it when the first Run is provisioned)
        services.AddSettingsGroup<BridgeOptions>(configuration, BridgeOptions.SectionName, BridgeOptions.Validate);
        services.AddDockerSocket(configuration);
        // the Incus Settings group (ADR-0011, ticket #120): the provisioning knobs come from
        // the settings file, the machine-plane values from env — no defaults, validated on
        // first read. Incus-mode consumers read the group at startup (the readiness gate,
        // the VM manager), so a missing or invalid key fails host startup naming the key;
        // direct mode never reads the group.
        services.AddSettingsGroup<IncusOptions>(configuration, IncusOptions.SectionName, IncusOptions.Validate);
        // ADR-0010: incus mode is opt-in; direct (the default) keeps today's readiness set
        // unchanged. In incus mode the app host's readiness set gains the Incus gate — daemon
        // reachable, base VM image present — so misconfiguration fails fast, not mid-Run.
        // The docker gate stays in both modes: the container provisioning contract is the
        // same Docker API in both postures — only the daemon endpoint differs (ticket #85:
        // incus mode provisions the agent container on the workflow VM's daemon, and direct
        // mode still needs the host daemon for the agent containers' substrate).
        // One parse of the mode key is the authority — the machine-plane options are pinned to
        // it so the registration gate and every later ProvisionMode reader can never disagree.
        // The key is machine-plane env (ADR-0011): the posture depends on what the machine
        // has (CI has no Incus); a missing value is an explicit registration error, an
        // unknown value fails the parse.
        var provisionMode = configuration.GetValue<ProvisionMode?>(
            $"{RunWorkerEnvOptions.SectionName}:{nameof(RunWorkerEnvOptions.ProvisionMode)}")
            ?? throw new ConfigException(
                $"configuration error: {RunWorkerEnvOptions.SectionName}:{nameof(RunWorkerEnvOptions.ProvisionMode)} is missing from the environment");
        services.PostConfigure<RunWorkerEnvOptions>(options => options.ProvisionMode = provisionMode);
        services.AddSingleton<IContainerProvisioner, DockerProvisioningClient>();
        if (provisionMode == ProvisionMode.Incus)
        {
            services.AddSingleton<IReadinessCheck, IncusReadinessCheck>();
            // the per-Workflow VM lifecycle (ADR-0010): the client speaks the Incus REST API
            // over the restricted TLS transport (ticket #92), the consumer drives the lifecycle through the manager
            // seam, and the worker's startup reaps registry-unknown VMs. Container provisioning
            // follows the substrate (ticket #85): the workflow VM's daemon, from the registry.
            services.AddSingleton<IVmProvisioner, IncusProvisioningClient>();
            // the daemon-config restart's liveness verification (ticket #85) — the manager polls it
            services.AddSingleton<IVmDaemonProbe, VmDaemonProbe>();
            services.AddSingleton<IWorkflowVmManager, WorkflowVmManager>();
            services.AddSingleton<IContainerProvisionerSource, IncusContainerProvisionerSource>();
            services.AddHostedService<VmStartupReaper>();
            // the idle VM sweep (ticket #111): the periodic safety net behind the
            // settle-stops — stops a RUNNING registry-known VM whose workflow has no
            // in-flight run (deploy drift, a park with a dead worker, a lost settle)
            services.AddHostedService<VmIdleSweeper>();
        }
        else
        {
            services.AddSingleton<IWorkflowVmManager>(NullWorkflowVmManager.Instance);
            services.AddSingleton<IContainerProvisionerSource>(sp =>
                new DirectContainerProvisionerSource(sp.GetRequiredService<IContainerProvisioner>()));
        }
        // the durable run registry; requires AddEventLog on the host (shares its connection)
        services.AddSingleton(sp => new RunRegistryStore(
            configuration.GetConnectionString("DefaultDb")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultDb is not configured")));

        if (configuration.GetValue<bool?>($"Workers:RunWorker:Enabled") is not true)
            return services;

        // the consumer runs in both postures; the VM manager seam no-ops in direct mode
        services.AddSingleton<RunWorkerConsumer>();
        services.AddSingleton<IEventConsumer>(sp => sp.GetRequiredService<RunWorkerConsumer>());
        services.AddHostedService<EventConsumerRunner<RunWorkerConsumer>>();
        services.AddHostedService<RunWatchdog>();
        return services;
    }

    /// <summary>Maps the Bridge egress endpoint on the app host.</summary>
    public static WebApplication MapRunWorker(this WebApplication app)
    {
        var store = app.Services.GetRequiredService<RunRegistryStore>();
        var log = app.Services.GetRequiredService<IEventLog>();
        return app.MapAgentEventsEndpoint(store, log);
    }
}

