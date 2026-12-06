using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PiAgent.Events.Delivery;
using PiAgent.Platform.Http;
using PiAgent.RunWorker.Docker;
using PiAgent.RunWorker;
using PiAgent.RunWorker.Incus;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The `RunWorker:ProvisionMode` switch (ADR-0010): default `direct` keeps today's
/// readiness set unchanged; `incus` adds the Incus readiness gate to /readyz. An unknown
/// mode fails fast at registration instead of starting a half-configured posture.
/// </summary>
public sealed class RunWorkerRegistrationTests
{
    private static ServiceProvider Host(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => KeyValuePair.Create<string, string?>(s.Key, s.Value)))
            .Build();
        var services = new ServiceCollection()
            .AddLogging(); // the provisioning clients log; the app host adds logging itself
        services.AddOptions<EventLogOptions>().Bind(configuration.GetSection(EventLogOptions.SectionName)); // AddEventLog is the app host's
        return services.AddRunWorker(configuration).BuildServiceProvider();
    }

    [Fact]
    public async Task Default_configuration_is_direct_and_registers_no_incus_readiness_check()
    {
        using var host = Host();

        var options = host.GetRequiredService<IOptions<RunWorkerOptions>>().Value;
        Assert.Equal(ProvisionMode.Direct, options.ProvisionMode);
        var checks = await ReadinessNames(host);
        Assert.DoesNotContain("incus", checks);
        Assert.Contains("docker", checks); // the existing readiness set is untouched
    }

    [Fact]
    public async Task Incus_mode_adds_the_incus_readiness_check_to_the_set()
    {
        using var host = Host(("RunWorker:ProvisionMode", "incus"));

        Assert.Equal(ProvisionMode.Incus, host.GetRequiredService<IOptions<RunWorkerOptions>>().Value.ProvisionMode);
        var checks = await ReadinessNames(host);
        Assert.Contains("incus", checks);
        Assert.Contains("docker", checks);
        // the check itself resolves against the bound Incus options
        var check = host.GetServices<IReadinessCheck>().Single(c => c.Name == "incus");
        Assert.IsType<IncusReadinessCheck>(check);
    }

    [Fact]
    public void An_unknown_provision_mode_fails_fast_at_registration()
    {
        Assert.ThrowsAny<Exception>(() => Host(("RunWorker:ProvisionMode", "docker")));
    }

    [Fact]
    public void Direct_mode_registers_the_no_op_vm_manager_and_no_reaper()
    {
        using var host = Host();

        var manager = host.GetRequiredService<IWorkflowVmManager>();
        Assert.IsType<NullWorkflowVmManager>(manager);
        Assert.DoesNotContain(host.GetServices<IHostedService>(), s => s is VmStartupReaper);
    }

    [Fact]
    public void Incus_mode_registers_the_real_vm_manager_and_the_startup_reaper()
    {
        // the real manager resolves the durable registry, so the host must carry a db string
        using var host = Host(
            ("RunWorker:ProvisionMode", "incus"),
            ("EventLog:ConnectionString", "Host=localhost;Database=unused;Username=u;Password=p"));

        var manager = host.GetRequiredService<IWorkflowVmManager>();
        Assert.IsType<WorkflowVmManager>(manager);
        Assert.Contains(host.GetServices<IHostedService>(), s => s is VmStartupReaper);
    }

    [Fact]
    public void The_provisioner_source_follows_the_posture()
    {
        // ticket #85: direct mode provisions on the host daemon; incus mode on the workflow
        // VM's daemon — the same Docker API contract, the endpoint differs
        using var direct = Host();
        Assert.IsType<DirectContainerProvisionerSource>(direct.GetRequiredService<IContainerProvisionerSource>());

        using var incus = Host(
            ("RunWorker:ProvisionMode", "incus"),
            ("EventLog:ConnectionString", "Host=localhost;Database=unused;Username=u;Password=p"));
        Assert.IsType<IncusContainerProvisionerSource>(incus.GetRequiredService<IContainerProvisionerSource>());
    }

    private static async Task<List<string>> ReadinessNames(ServiceProvider host) =>
        (await Task.WhenAll(host.GetServices<IReadinessCheck>().Select(async c => c.Name))).ToList();
}
