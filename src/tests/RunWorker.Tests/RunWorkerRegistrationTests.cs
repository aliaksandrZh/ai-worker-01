using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Http;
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
        return new ServiceCollection().AddRunWorker(configuration).BuildServiceProvider();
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

    private static async Task<List<string>> ReadinessNames(ServiceProvider host) =>
        (await Task.WhenAll(host.GetServices<IReadinessCheck>().Select(async c => c.Name))).ToList();
}
