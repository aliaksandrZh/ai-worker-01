using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PiAgent.Events.Delivery;
using PiAgent.Platform.Config;
using PiAgent.Platform.Http;
using PiAgent.RunWorker.Docker;
using PiAgent.RunWorker;
using PiAgent.RunWorker.Incus;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The `RunWorker:ProvisionMode` switch (ADR-0010) read from the settings file (ADR-0011):
/// `direct` keeps today's readiness set unchanged; `incus` adds the Incus readiness gate to
/// /readyz. The mode is read once at registration — a missing key is an explicit error
/// naming the key, an unknown mode fails fast at registration instead of starting a
/// half-configured posture. The group's other keys follow AddSettingsGroup: a missing key
/// errors naming `RunWorker:<Key>` when the group is first read.
/// </summary>
public sealed class RunWorkerRegistrationTests
{
    // the settings-file fixture: the committed deploy/config/settings.json's RunWorker group,
    // every value explicit (ADR-0011 — the "value absent" case is a missing key)
    private const string FixtureJson = """
        {
          "RunWorker": {
            "ProvisionMode": "direct",
            "WorkspaceRoot": "/var/lib/pi-agent/runs",
            "SecretsDir": "/etc/pi-agent/secrets",
            "AgentNetwork": "pi-agent-net",
            "CallbackBaseUrl": "http://app-host:8080",
            "ImageTag": "latest",
            "RunTimeoutSeconds": 14400,
            "StopGraceSeconds": 60,
            "ContainerUserId": 1000,
            "IdleSweepSeconds": 60,
            "IdleVmStopMinutes": 10
          }
        }
        """;

    private static ServiceProvider Host(string? settingsJson = null, params (string Key, string Value)[] settings)
    {
        var configRoot = Path.Combine(Path.GetTempPath(), "pi-runworker-registration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(configRoot);
        File.WriteAllText(Path.Combine(configRoot, "settings.json"), settingsJson ?? FixtureJson);

        var configuration = new ConfigurationBuilder()
            .AddSettingsFile(configRoot)
            .AddInMemoryCollection(settings.Select(s => KeyValuePair.Create<string, string?>(s.Key, s.Value)))
            .Build();
        var services = new ServiceCollection()
            .AddLogging(); // the provisioning clients log; the app host adds logging itself
        services.AddOptions<EventLogOptions>().Bind(configuration.GetSection(EventLogOptions.SectionName)); // AddEventLog is the app host's
        return services.AddRunWorker(configuration).BuildServiceProvider();
    }

    [Fact]
    public async Task The_settings_file_posture_is_direct_and_registers_no_incus_readiness_check()
    {
        using var host = Host();

        var options = host.GetRequiredService<IOptionsMonitor<RunWorkerOptions>>().CurrentValue;
        Assert.Equal(ProvisionMode.Direct, options.ProvisionMode);
        var checks = await ReadinessNames(host);
        Assert.DoesNotContain("incus", checks);
        Assert.Contains("docker", checks); // the existing readiness set is untouched
    }

    [Fact]
    public async Task Incus_mode_adds_the_incus_readiness_check_to_the_set()
    {
        using var host = Host(null, ("RunWorker:ProvisionMode", "incus"));

        Assert.Equal(ProvisionMode.Incus,
            host.GetRequiredService<IOptionsMonitor<RunWorkerOptions>>().CurrentValue.ProvisionMode);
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
        Assert.ThrowsAny<Exception>(() => Host(null, ("RunWorker:ProvisionMode", "docker")));
    }

    [Fact]
    public void A_missing_provision_mode_key_fails_registration_naming_the_key()
    {
        var withoutMode = """
            {
              "RunWorker": {
                "WorkspaceRoot": "/var/lib/pi-agent/runs",
                "SecretsDir": "/etc/pi-agent/secrets",
                "AgentNetwork": "pi-agent-net",
                "CallbackBaseUrl": "http://app-host:8080",
                "ImageTag": "latest",
                "RunTimeoutSeconds": 14400,
                "StopGraceSeconds": 60,
                "ContainerUserId": 1000,
                "IdleSweepSeconds": 60,
                "IdleVmStopMinutes": 10
              }
            }
            """;

        var failure = Assert.Throws<ConfigException>(() => Host(withoutMode));
        Assert.Contains("RunWorker:ProvisionMode", failure.Message);
    }

    [Fact]
    public void A_missing_group_key_fails_when_the_group_is_read_naming_the_key()
    {
        var withoutTimeout = """
            {
              "RunWorker": {
                "ProvisionMode": "direct",
                "SecretsDir": "/etc/pi-agent/secrets",
                "AgentNetwork": "pi-agent-net",
                "CallbackBaseUrl": "http://app-host:8080",
                "ImageTag": "latest",
                "StopGraceSeconds": 60,
                "ContainerUserId": 1000,
                "IdleSweepSeconds": 60,
                "IdleVmStopMinutes": 10,
                "WorkspaceRoot": "/var/lib/pi-agent/runs"
              }
            }
            """;

        using var host = Host(withoutTimeout);
        var failure = Assert.Throws<ConfigException>(
            () => host.GetRequiredService<IOptions<RunWorkerOptions>>().Value);
        Assert.Contains("RunWorker:RunTimeoutSeconds", failure.Message);
    }

    [Fact]
    public void An_invalid_group_value_fails_naming_the_key()
    {
        using var host = Host(null, ("RunWorker:IdleSweepSeconds", "0"));
        var failure = Assert.Throws<ConfigException>(
            () => host.GetRequiredService<IOptions<RunWorkerOptions>>().Value);
        Assert.Contains("RunWorker:IdleSweepSeconds", failure.Message);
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
        using var host = Host(null,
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

        using var incus = Host(null,
            ("RunWorker:ProvisionMode", "incus"),
            ("EventLog:ConnectionString", "Host=localhost;Database=unused;Username=u;Password=p"));
        Assert.IsType<IncusContainerProvisionerSource>(incus.GetRequiredService<IContainerProvisionerSource>());
    }

    [Fact]
    public void The_committed_settings_file_carries_the_explicit_RunWorker_group()
    {
        // deploy/config/settings.json is the config plane (ADR-0011): the file the deployed
        // host reads — this is the contract test that it stays explicit and valid
        var path = FindCommittedSettingsFile();
        var json = File.ReadAllText(path);

        var section = JsonDocument.Parse(System.Text.RegularExpressions.Regex
            .Replace(json, @"^\s*//.*$", "", System.Text.RegularExpressions.RegexOptions.Multiline))
            .RootElement.GetProperty("RunWorker");
        foreach (var key in new[] { "ProvisionMode", "WorkspaceRoot", "SecretsDir", "AgentNetwork",
                     "CallbackBaseUrl", "ImageTag", "RunTimeoutSeconds", "StopGraceSeconds",
                     "ContainerUserId", "IdleSweepSeconds", "IdleVmStopMinutes" })
            Assert.True(section.TryGetProperty(key, out _), $"the committed RunWorker group is missing '{key}'");

        // and the group binds cleanly through the registration seam (validation included)
        var configuration = new ConfigurationBuilder()
            .AddSettingsFile(Path.GetDirectoryName(path))
            .Build();
        var services = new ServiceCollection().AddSettingsGroup<RunWorkerOptions>(
            configuration, RunWorkerOptions.SectionName, RunWorkerOptions.Validate);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RunWorkerOptions>>().Value;
        Assert.NotEqual(default, options);
        Assert.Equal(ProvisionMode.Direct, options.ProvisionMode);
    }

    private static string FindCommittedSettingsFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "deploy", "config", "settings.json")))
            dir = dir.Parent;
        Assert.NotNull(dir); // the test assembly always runs inside the repo
        return Path.Combine(dir!.FullName, "deploy", "config", "settings.json");
    }

    private static async Task<List<string>> ReadinessNames(ServiceProvider host) =>
        (await Task.WhenAll(host.GetServices<IReadinessCheck>().Select(async c => c.Name))).ToList();
}
