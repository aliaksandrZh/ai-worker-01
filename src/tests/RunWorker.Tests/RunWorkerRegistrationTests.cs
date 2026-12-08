using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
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
    /// <summary>The Incus group's effective values the incus-mode host carries: the
    /// machine plane from env (compose.incus.yaml) and the settings-file keys from the
    /// committed settings.json (ticket #120) — here as one flat list, since these tests
    /// observe registration shape, not the file machinery.</summary>
    private static readonly (string Key, string Value)[] IncusConfig =
    [
        ("Incus:Endpoint", "https://127.0.0.1:8443"),
        ("Incus:CertificateFile", "/etc/pi-agent/secrets/incus-client.pem"),
        ("Incus:Project", "azh"),
        ("Incus:BridgeIp", "10.154.34.1"),
        ("Incus:ServerFingerprint", ""),
        ("Incus:BaseImageFingerprint", "base-fingerprint"),
        ("Incus:RegistryPort", "5000"),
        ("Incus:VmCpu", "6"),
        ("Incus:VmMemory", "6GiB"),
        ("Incus:MaxActiveVms", "3"),
        ("Incus:DaemonPortBase", "23000"),
        ("Incus:DaemonPortRange", "200"),
        ("Incus:VmStartTimeoutSeconds", "120"),
        ("Incus:DaemonRestartTimeoutSeconds", "30"),
        ("Incus:VmAgentBootTimeoutSeconds", "60"),
        ("Incus:WorkspaceRoot", "/var/lib/pi-agent/workspaces"),
        ("Incus:DaemonDropInName", "40-tcp-listener.conf"),
        ("Incus:BridgeNetwork", "incusbr0"),
        ("Incus:DockerDaemonPort", "2375"),
        ("Incus:BaseImageAlias", "azh-run-base"),
        ("Incus:BaseImageBuildVm", "azh-img-build"),
        ("Incus:OperationWaitSeconds", "600"),
        ("Incus:ConnectTimeoutSeconds", "5"),
        ("Incus:ReadinessTimeoutSeconds", "3"),
        ("Incus:AgentBootPollIntervalSeconds", "1"),
        ("Incus:DaemonPollIntervalSeconds", "1"),
    ];

    private static ServiceProvider Host(params (string Key, string? Value)[] settings)
    {
        // the posture: direct unless a test overrides it — the same default the app host's
        // compose wiring carries while it still forwards the machine keys
        var allSettings = settings.Any(s => s.Key == "RunWorker:ProvisionMode")
            ? []
            : new List<KeyValuePair<string, string?>> { new("RunWorker:ProvisionMode", "direct") };
        // the worker gates are settings now (WorkersOptions): the read demands the whole
        // group — the tests default every gate off unless they override it
        allSettings.AddRange(new List<KeyValuePair<string, string?>> {
            new("Workers:Orchestrator:Enabled", "false"),
            new("Workers:Publisher:Enabled", "false"),
            new("Workers:GithubSync:Enabled", "false"),
            new("Workers:RunWorker:Enabled", "false"),
        });
        // the Run Worker group as the committed settings.json carries it (a test may
        // override any of these by passing the same key; ProvisionMode is handled above)
        allSettings.AddRange(new List<KeyValuePair<string, string?>> {
            new("RunWorker:AgentNetwork", "pi-agent-net"),
            new("RunWorker:CallbackBaseUrl", "http://app-host:8080"),
            new("RunWorker:ImageTag", "latest"),
            new("RunWorker:RunTimeoutSeconds", "14400"),
            new("RunWorker:StopGraceSeconds", "60"),
            new("RunWorker:ContainerUserId", "1000"),
            new("RunWorker:IdleSweepSeconds", "60"),
            new("RunWorker:IdleVmStopMinutes", "10"),
            new("RunWorker:WorkspaceRoot", "/var/lib/pi-agent/runs"),
            new("RunWorker:WorkspaceHostRoot", "/var/lib/pi-agent/runs"),
            new("RunWorker:SecretsDir", "/etc/pi-agent/secrets"),
            new("RunWorker:SecretsHostDir", "/etc/pi-agent/secrets"),
            new("RunWorker:StubBehavior", "succeed"),
            new("RunWorker:StubSpecApproval", "false"),
            new("RunWorker:IncusCallbackPort", "8080"),
            new("RunWorker:ContainerStartTimeoutSeconds", "30"),
            new("RunWorker:ContainerStatusPollIntervalSeconds", "1"),
            new("RunWorker:WatchdogPollIntervalSeconds", "30"),
        });
        allSettings.AddRange(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)));
        // the Docker Settings group as the committed settings.json carries it (a test may
        // override any of these by passing the same key)
        allSettings.AddRange(new List<KeyValuePair<string, string?>> {
            new("Docker:SocketPath", "/var/run/docker.sock"),
            new("Docker:SocketConnectTimeoutSeconds", "5"),
            new("Docker:ReadinessConnectTimeoutSeconds", "2"),
            new("Docker:ReadinessRequestTimeoutSeconds", "3"),
        });
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(allSettings)
            .Build();
        var services = new ServiceCollection()
            .AddLogging(); // the provisioning clients log; the app host adds logging itself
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
            [("RunWorker:ProvisionMode", "incus"),
             ("ConnectionStrings:DefaultDb", "Host=localhost;Database=unused;Username=u;Password=p"),
             ..IncusConfig]);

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
            [("RunWorker:ProvisionMode", "incus"),
             ("ConnectionStrings:DefaultDb", "Host=localhost;Database=unused;Username=u;Password=p"),
             ..IncusConfig]);
        Assert.IsType<IncusContainerProvisionerSource>(incus.GetRequiredService<IContainerProvisionerSource>());
    }

    private static async Task<List<string>> ReadinessNames(ServiceProvider host) =>
        (await Task.WhenAll(host.GetServices<IReadinessCheck>().Select(async c => c.Name))).ToList();
}
