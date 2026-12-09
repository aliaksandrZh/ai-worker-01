using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Config;
using PiAgent.RunWorker.Incus;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The Incus Settings group resolved the production way — bound from a fixture settings.json
/// through the settings-file machinery (ADR-0011, ticket #120): the provisioning knobs carry
/// no code defaults, a missing or invalid key is an explicit error naming the key, and the
/// machine-plane values ride in through env exactly as compose.incus.yaml wires them.
/// </summary>
public sealed class IncusSettingsTests
{
    /// <summary>The machine-plane env wiring as compose.incus.yaml delivers it.</summary>
    private static readonly Dictionary<string, string?> MachineEnv = new()
    {
        ["Incus:Endpoint"] = "https://127.0.0.1:8443",
        ["Incus:CertificateFile"] = "/etc/pi-agent/secrets/incus-client.pem",
        ["Incus:Project"] = "azh",
        ["Incus:BridgeIp"] = "10.154.34.1",
        ["Incus:ServerFingerprint"] = "",
        ["Incus:BaseImageFingerprint"] = "base-fingerprint",
        ["Incus:RegistryPort"] = "5000",
    };

    /// <summary>The settings-file → Incus group path the app host runs: the fixture file
    /// (its `Incus` section is `json`) joined with env, registered through the shared
    /// Settings-group machinery. Tests observe the settings the file drives through this
    /// seam (the value-absent case is a missing key, per ADR-0011's test consequence).</summary>
    internal static IncusOptions Resolve(string json, Dictionary<string, string?>? env = null)
    {
        // a unique config root per resolve: the fixture file is per-test, and the test
        // classes resolve concurrently
        var configRoot = Path.Combine(
            Path.GetTempPath(), "pi-incus-settings-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(configRoot);
        File.WriteAllText(Path.Combine(configRoot, "settings.json"), $$"""
            {
              "Incus": {{json}}
            }
            """);
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(configRoot, "settings.json"), optional: false)
            .AddInMemoryCollection(env ?? MachineEnv)
            .Build();
        var services = new ServiceCollection();
        services.AddSettingsGroup<IncusOptions>(configuration, IncusOptions.SectionName, IncusOptions.Validate);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<IncusOptions>>().Value;
    }

    [Fact]
    public void The_file_s_values_bind_without_code_defaults()
    {
        // every knob is explicit in the file; nothing falls back to a code default
        var options = Resolve("""
            {
              "VmCpu": 2,
              "VmMemory": "3GiB",
              "MaxActiveVms": 1,
              "DaemonPortBase": 23001,
              "DaemonPortRange": 7,
              "VmStartTimeoutSeconds": 11,
              "DaemonRestartTimeoutSeconds": 12,
              "VmAgentBootTimeoutSeconds": 13,
              "WorkspaceRoot": "/vm/workspaces",
              "DaemonDropInName": "40-tcp-listener.conf",
              "BridgeNetwork": "incusbr0",
              "DockerDaemonPort": 2375,
              "BaseImageAlias": "azh-run-base",
              "BaseImageBuildVm": "azh-img-build",
              "OperationWaitSeconds": 600,
              "ConnectTimeoutSeconds": 5,
              "ReadinessTimeoutSeconds": 3,
              "AgentBootPollIntervalSeconds": 1,
              "DaemonPollIntervalSeconds": 1
            }
            """);

        Assert.Equal(2, options.VmCpu);
        Assert.Equal("3GiB", options.VmMemory);
        Assert.Equal(1, options.MaxActiveVms);
        Assert.Equal(23001, options.DaemonPortBase);
        Assert.Equal(7, options.DaemonPortRange);
        Assert.Equal(11, options.VmStartTimeoutSeconds);
        Assert.Equal(12, options.DaemonRestartTimeoutSeconds);
        Assert.Equal(13, options.VmAgentBootTimeoutSeconds);
        Assert.Equal("/vm/workspaces", options.WorkspaceRoot);
        Assert.Equal("40-tcp-listener.conf", options.DaemonDropInName);
        Assert.Equal("incusbr0", options.BridgeNetwork);
        Assert.Equal(2375, options.DockerDaemonPort);
        Assert.Equal("azh-run-base", options.BaseImageAlias);
        Assert.Equal("azh-img-build", options.BaseImageBuildVm);
        Assert.Equal(600, options.OperationWaitSeconds);
        Assert.Equal(5, options.ConnectTimeoutSeconds);
        Assert.Equal(3, options.ReadinessTimeoutSeconds);
        Assert.Equal(1, options.AgentBootPollIntervalSeconds);
        Assert.Equal(1, options.DaemonPollIntervalSeconds);
        // the machine plane rides in through env, not the file
        Assert.Equal("https://127.0.0.1:8443", options.Endpoint);
        Assert.Equal("10.154.34.1", options.BridgeIp);
        Assert.Equal(5000, options.RegistryPort);
    }

    [Fact]
    public void A_missing_key_fails_naming_the_key()
    {
        // VmCpu absent — there is no code default to fall back on
        var exception = Assert.Throws<ConfigException>(() => Resolve("""
            {
              "VmMemory": "3GiB",
              "MaxActiveVms": 1,
              "DaemonPortBase": 23001,
              "DaemonPortRange": 7,
              "VmStartTimeoutSeconds": 11,
              "DaemonRestartTimeoutSeconds": 12,
              "VmAgentBootTimeoutSeconds": 13,
              "WorkspaceRoot": "/vm/workspaces",
              "DaemonDropInName": "40-tcp-listener.conf",
              "BridgeNetwork": "incusbr0",
              "DockerDaemonPort": 2375,
              "BaseImageAlias": "azh-run-base",
              "BaseImageBuildVm": "azh-img-build",
              "OperationWaitSeconds": 600,
              "ConnectTimeoutSeconds": 5,
              "ReadinessTimeoutSeconds": 3,
              "AgentBootPollIntervalSeconds": 1,
              "DaemonPollIntervalSeconds": 1
            }
            """));

        Assert.Contains("Incus:VmCpu", exception.Message);
    }

    [Fact]
    public void An_invalid_key_fails_naming_the_key()
    {
        var exception = Assert.Throws<ConfigException>(() => Resolve("""
            {
              "VmCpu": 0,
              "VmMemory": "3GiB",
              "MaxActiveVms": 1,
              "DaemonPortBase": 23001,
              "DaemonPortRange": 7,
              "VmStartTimeoutSeconds": 11,
              "DaemonRestartTimeoutSeconds": 12,
              "VmAgentBootTimeoutSeconds": 13,
              "WorkspaceRoot": "/vm/workspaces",
              "DaemonDropInName": "40-tcp-listener.conf",
              "BridgeNetwork": "incusbr0",
              "DockerDaemonPort": 2375,
              "BaseImageAlias": "azh-run-base",
              "BaseImageBuildVm": "azh-img-build",
              "OperationWaitSeconds": 600,
              "ConnectTimeoutSeconds": 5,
              "ReadinessTimeoutSeconds": 3,
              "AgentBootPollIntervalSeconds": 1,
              "DaemonPollIntervalSeconds": 1
            }
            """));

        Assert.Contains("Incus:VmCpu", exception.Message);
    }
    [Fact]
    public void A_drop_in_name_systemd_would_ignore_fails()
    {
        // systemd only reads .conf drop-ins, and the name must stay one path segment:
        // the worker compares the VM's file byte-for-byte at Incus:DaemonDropInName under
        // the fixed directory — a segment-bearing name would point the read-back at a
        // path the base image never baked
        foreach (var bad in new[] { "", "listener", "sub/dir.conf", "40-tcp.conf.bak" })
        {
            var exception = Assert.Throws<ConfigException>(() => Resolve($$"""
                {
                  "VmCpu": 2,
                  "VmMemory": "3GiB",
                  "MaxActiveVms": 1,
                  "DaemonPortBase": 23001,
                  "DaemonPortRange": 7,
                  "VmStartTimeoutSeconds": 11,
                  "DaemonRestartTimeoutSeconds": 12,
                  "VmAgentBootTimeoutSeconds": 13,
                  "WorkspaceRoot": "/vm/workspaces",
                  "DaemonDropInName": "{{bad}}",
                  "BridgeNetwork": "incusbr0",
                  "DockerDaemonPort": 2375,
                  "BaseImageAlias": "azh-run-base",
                  "BaseImageBuildVm": "azh-img-build",
                  "OperationWaitSeconds": 600,
                  "ConnectTimeoutSeconds": 5,
                  "ReadinessTimeoutSeconds": 3,
                  "AgentBootPollIntervalSeconds": 1,
                  "DaemonPollIntervalSeconds": 1
                }
                """));

            Assert.Contains("Incus:DaemonDropInName", exception.Message);
        }
    }
}

