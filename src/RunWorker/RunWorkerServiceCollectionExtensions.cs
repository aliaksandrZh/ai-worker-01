using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Delivery;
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
        services.AddOptions<RunWorkerOptions>().Bind(configuration.GetSection(RunWorkerOptions.SectionName));
        services.AddDockerSocket(configuration);
        services.AddOptions<IncusOptions>().Bind(configuration.GetSection(IncusOptions.SectionName));
        services.AddSingleton<IContainerProvisioner, DockerProvisioningClient>();
        // ADR-0010: incus mode is opt-in; direct (the default) keeps today's readiness set
        // unchanged. In incus mode the app host's readiness set gains the Incus gate — daemon
        // reachable, base VM image present — so misconfiguration fails fast, not mid-Run.
        // The docker gate stays in both modes: provisioning still provisions agent containers
        // against the host daemon until the incus provisioning module takes over (#81+).
        // One parse of the mode key is the authority — the bound options are pinned to it so
        // the registration gate and every later ProvisionMode reader can never disagree.
        var provisionMode = configuration.GetValue(
            $"{RunWorkerOptions.SectionName}:{nameof(RunWorkerOptions.ProvisionMode)}", ProvisionMode.Direct);
        services.PostConfigure<RunWorkerOptions>(options => options.ProvisionMode = provisionMode);
        if (provisionMode == ProvisionMode.Incus)
        {
            services.AddSingleton<IReadinessCheck, IncusReadinessCheck>();
            // the per-Workflow VM lifecycle (ADR-0010): the client speaks the Incus REST API
            // over its unix socket, the consumer drives the lifecycle through the manager
            // seam, and the worker's startup reaps registry-unknown VMs
            services.AddSingleton<IVmProvisioner, IncusProvisioningClient>();
            services.AddSingleton<IWorkflowVmManager, WorkflowVmManager>();
            services.AddHostedService<VmStartupReaper>();
        }
        else
        {
            services.AddSingleton<IWorkflowVmManager>(NullWorkflowVmManager.Instance);
        }
        // the durable run registry; requires AddEventLog on the host (shares its connection)
        services.AddSingleton<RunRegistryStore>();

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

