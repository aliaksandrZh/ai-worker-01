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
        var provisionMode = configuration.GetValue(
            $"{RunWorkerOptions.SectionName}:{nameof(RunWorkerOptions.ProvisionMode)}", ProvisionMode.Direct);
        if (provisionMode == ProvisionMode.Incus)
            services.AddSingleton<IReadinessCheck, IncusReadinessCheck>();
        // the durable run registry; requires AddEventLog on the host (shares its connection)
        services.AddSingleton<RunRegistryStore>();

        if (configuration.GetValue<bool?>($"Workers:RunWorker:Enabled") is not true)
            return services;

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

