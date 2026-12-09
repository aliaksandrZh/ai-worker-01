using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PiAgent.RunWorker.Incus;
using static PiAgent.RunWorker.Tests.IncusResponses;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The IncusProvisioningClient's raw-API status mapping over a fake HTTP handler (the same
/// raw-HTTP surface, no Incus daemon): 200/sync → the mapped outcome,
/// 404 → already-gone, 409 → the caller's collision policy, anything else keeps the
/// failure semantics (IncusProvisioningException). Prior art: DockerProvisioningClientTests.
/// </summary>
public sealed class IncusProvisioningClientTests
{
    private static IncusProvisioningClient Client(FakeIncusHandler handler, int agentBootTimeoutMs = 5_000)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://127.0.0.1:8443") };
        // the committed settings' operation wait (600s) and agent-boot poll (1s)
        return new(http, agentBootTimeoutMs, operationWaitSeconds: 600, agentBootPollIntervalMs: 1_000,
            NullLogger<IncusProvisioningClient>.Instance);
    }

    [Fact]
    public async Task GetVmState_maps_200_to_the_incus_status()
    {
        var handler = new FakeIncusHandler().Route(_ => InstanceState("Running"));
        var client = Client(handler);

        var snapshot = await client.GetVmStateAsync("wf-abc", CancellationToken.None);

        Assert.Equal("Running", snapshot.State);
        Assert.Equal("/1.0/instances/wf-abc/state", handler.Requests[0].PathAndQuery);
    }

    [Fact]
    public async Task GetVmState_maps_404_to_gone()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.NotFound, """{"type":"error","error":"not found","error_code":404}"""));
        var client = Client(handler);

        var snapshot = await client.GetVmStateAsync("wf-abc", CancellationToken.None);

        Assert.Equal("gone", snapshot.State);
    }

    private static readonly VmProxyDevice ProxyDevice = new("docker-daemon", "tcp:127.0.0.1:23751", "tcp:127.0.0.1:2375");
    private static readonly VmDiskDevice RunTreeDevice = new("run-tree", "/var/lib/pi-agent/runs/wf-abc", "/var/lib/pi-agent/runs/wf-abc");

    [Fact]
    public async Task CreateAsync_posts_the_instance_definition_with_devices_and_awaits_the_operation()
    {
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Post && r.RequestUri!.PathAndQuery == "/1.0/instances"
                ? AsyncOperation("/1.0/operations/op-1")
                : null)
            .Route(r => r.RequestUri!.PathAndQuery == "/1.0/operations/op-1/wait?timeout=600"
                ? OperationWait("Success")
                : null);
        var client = Client(handler);
        var plan = new VmPlan("wf-abc", "sha256:base-image", [ProxyDevice, RunTreeDevice]);

        await client.CreateAsync(plan, CancellationToken.None);

        var create = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        using var body = JsonDocument.Parse(create.Body);
        Assert.Equal("wf-abc", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("virtual-machine", body.RootElement.GetProperty("type").GetString());
        Assert.Equal("sha256:base-image", body.RootElement.GetProperty("source").GetProperty("fingerprint").GetString());
        var devices = body.RootElement.GetProperty("devices");
        var proxy = devices.GetProperty("docker-daemon");
        Assert.Equal("proxy", proxy.GetProperty("type").GetString());
        Assert.Equal("tcp:127.0.0.1:23751", proxy.GetProperty("listen").GetString());
        Assert.Equal("tcp:127.0.0.1:2375", proxy.GetProperty("connect").GetString());
        var disk = devices.GetProperty("run-tree");
        Assert.Equal("disk", disk.GetProperty("type").GetString());
        Assert.Equal("/var/lib/pi-agent/runs/wf-abc", disk.GetProperty("source").GetString());
        Assert.Equal("/var/lib/pi-agent/runs/wf-abc", disk.GetProperty("path").GetString());
        Assert.Contains(handler.Requests, r => r.PathAndQuery == "/1.0/operations/op-1/wait?timeout=600");
    }

    [Fact]
    public async Task CreateAsync_carries_the_plan_config_in_the_payload()
    {
        // ticket #100: the plan's config block (the VM's resource limits among others)
        // rides the create payload — the provisioned VM carries its limits from birth
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Post && r.RequestUri!.PathAndQuery == "/1.0/instances"
                ? AsyncOperation("/1.0/operations/op-1")
                : null)
            .Route(r => r.RequestUri!.PathAndQuery == "/1.0/operations/op-1/wait?timeout=600"
                ? OperationWait("Success")
                : null);
        var client = Client(handler);
        var plan = new VmPlan("wf-abc", "sha256:base-image", [ProxyDevice],
            new Dictionary<string, string> { ["limits.cpu"] = "6", ["limits.memory"] = "6GiB" });

        await client.CreateAsync(plan, CancellationToken.None);

        var create = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        using var body = JsonDocument.Parse(create.Body);
        var config = body.RootElement.GetProperty("config");
        Assert.Equal("6", config.GetProperty("limits.cpu").GetString());
        Assert.Equal("6GiB", config.GetProperty("limits.memory").GetString());
    }

    [Fact]
    public async Task CreateAsync_treats_409_as_already_created()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            Json(HttpStatusCode.Conflict, """{"type":"error","error":"already exists","error_code":409}"""));
        var client = Client(handler);

        await client.CreateAsync(new VmPlan("wf-abc", "sha256:base-image", [ProxyDevice, RunTreeDevice]), CancellationToken.None);

        Assert.Single(handler.Requests); // no delete/recreate churn: the VM holds no authoritative state
    }

    [Fact]
    public async Task CreateAsync_treats_a_500_already_exists_as_a_collision()
    {
        // observed against the real daemon: a create that raced an existing instance
        // answers 500 with the daemon's own "already exists" wording, not 409
        var handler = new FakeIncusHandler().Route(_ =>
            Json(HttpStatusCode.InternalServerError,
                """{"type":"error","status_code":500,"error":"Failed creating instance record: Instance \"wf-abc\" already exists"}"""));
        var client = Client(handler);

        await client.CreateAsync(new VmPlan("wf-abc", "sha256:base-image", [ProxyDevice, RunTreeDevice]), CancellationToken.None);

        Assert.Single(handler.Requests); // no delete/recreate churn: the VM holds no authoritative state
    }

    [Fact]
    public async Task CreateAsync_still_throws_on_an_unrelated_500()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            Json(HttpStatusCode.InternalServerError, """{"type":"error","status_code":500,"error":"storage pool unavailable"}"""));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.CreateAsync(new VmPlan("wf-abc", "sha256:base-image", [ProxyDevice, RunTreeDevice]), CancellationToken.None));
    }

    [Fact]
    public async Task CreateAsync_throws_on_an_unexpected_status()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.ServiceUnavailable, "daemon down"));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.CreateAsync(new VmPlan("wf-abc", "sha256:base-image", []), CancellationToken.None));
    }

    [Fact]
    public async Task CreateAsync_throws_when_the_operation_fails()
    {
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Post ? AsyncOperation("/1.0/operations/op-1") : null)
            .Route(_ => OperationWait("Failure", err: "no storage pool space"));
        var client = Client(handler);

        var exception = await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.CreateAsync(new VmPlan("wf-abc", "sha256:base-image", []), CancellationToken.None));

        Assert.Contains("no storage pool space", exception.Message);
    }

    [Fact]
    public async Task StartAndWaitRunning_skips_the_start_when_already_running()
    {
        var handler = new FakeIncusHandler().Route(_ => InstanceState("Running"));
        var client = Client(handler);

        Assert.True(await client.StartAndWaitRunningAsync("wf-abc", TimeSpan.FromSeconds(5), CancellationToken.None));
        // idempotent: no state PUT when Incus already reports Running
        Assert.Equal("/1.0/instances/wf-abc/state", handler.Requests.Single().PathAndQuery);
    }

    [Fact]
    public async Task StartAndWaitRunning_starts_then_polls_until_running()
    {
        var states = new Queue<string>(["Stopped", "Running"]);
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.PathAndQuery == "/1.0/instances/wf-abc/state"
                ? InstanceState(states.Dequeue())
                : null)
            .Route(r => r.Method == HttpMethod.Put && r.RequestUri!.PathAndQuery == "/1.0/instances/wf-abc/state"
                ? AsyncOperation("/1.0/operations/op-1")
                : null)
            .Route(_ => OperationWait("Success"));
        var client = Client(handler);

        Assert.True(await client.StartAndWaitRunningAsync("wf-abc", TimeSpan.FromSeconds(5), CancellationToken.None));

        var put = handler.Requests.Single(r => r.Method == HttpMethod.Put);
        Assert.Equal("start", JsonDocument.Parse(put.Body).RootElement.GetProperty("action").GetString());
    }

    [Fact]
    public async Task StartAndWaitRunning_maps_a_vm_that_never_reaches_running_to_false()
    {
        var states = new Queue<string>(["Stopped", "Stopped"]);
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.PathAndQuery == "/1.0/instances/wf-abc/state"
                ? InstanceState(states.Dequeue())
                : null)
            .Route(r => r.Method == HttpMethod.Put ? AsyncOperation("/1.0/operations/op-1") : null)
            .Route(_ => OperationWait("Success"));
        var client = Client(handler);

        Assert.False(await client.StartAndWaitRunningAsync("wf-abc", TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task StartAndWaitRunning_treats_a_lost_start_race_as_success()
    {
        // another caller's start won between our state check and the PUT: Incus refuses, we re-check
        var states = new Queue<string>(["Stopped", "Running", "Running"]); // check, race re-check, poll
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.PathAndQuery == "/1.0/instances/wf-abc/state"
                ? InstanceState(states.Dequeue())
                : null)
            .Route(r => r.Method == HttpMethod.Put
                ? Json(HttpStatusCode.BadRequest, """{"type":"error","error":"instance is already running","error_code":400}""")
                : null);
        var client = Client(handler);

        Assert.True(await client.StartAndWaitRunningAsync("wf-abc", TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task StartAndWaitRunning_throws_when_the_vm_is_gone()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.NotFound, """{"type":"error","error":"not found","error_code":404}"""));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.StartAndWaitRunningAsync("wf-abc", TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task StartAndWaitRunning_throws_on_an_unexpected_status()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.ServiceUnavailable, "daemon down"));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.StartAndWaitRunningAsync("wf-abc", TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task Stop_skips_the_stop_when_already_stopped()
    {
        var handler = new FakeIncusHandler().Route(_ => InstanceState("Stopped"));
        var client = Client(handler);

        Assert.True(await client.StopAsync("wf-abc", CancellationToken.None));
        // idempotent: no state PUT when Incus already reports Stopped
        Assert.Equal("/1.0/instances/wf-abc/state", handler.Requests.Single().PathAndQuery);
    }

    [Fact]
    public async Task Stop_stops_a_running_vm()
    {
        var handler = new FakeIncusHandler()
            .Route(_ => InstanceState("Running"))
            .Route(r => r.Method == HttpMethod.Put && r.RequestUri!.PathAndQuery == "/1.0/instances/wf-abc/state"
                ? AsyncOperation("/1.0/operations/op-1")
                : null)
            .Route(_ => OperationWait("Success"));
        var client = Client(handler);

        Assert.True(await client.StopAsync("wf-abc", CancellationToken.None));

        var put = handler.Requests.Single(r => r.Method == HttpMethod.Put);
        Assert.Equal("stop", JsonDocument.Parse(put.Body).RootElement.GetProperty("action").GetString());
    }

    [Fact]
    public async Task Stop_maps_a_gone_vm_to_true()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.NotFound, """{"type":"error","error":"not found","error_code":404}"""));
        var client = Client(handler);

        Assert.True(await client.StopAsync("wf-abc", CancellationToken.None));
    }

    [Fact]
    public async Task Stop_treats_a_lost_stop_race_as_success()
    {
        // another caller's stop won between our state check and the PUT: Incus refuses, we re-check
        var states = new Queue<string>(["Running", "Stopped"]);
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.PathAndQuery == "/1.0/instances/wf-abc/state"
                ? InstanceState(states.Dequeue())
                : null)
            .Route(r => r.Method == HttpMethod.Put
                ? Json(HttpStatusCode.BadRequest, """{"type":"error","error":"instance is not running","error_code":400}""")
                : null);
        var client = Client(handler);

        Assert.True(await client.StopAsync("wf-abc", CancellationToken.None));
    }

    [Fact]
    public async Task Stop_throws_when_the_stop_operation_fails_and_the_vm_is_still_running()
    {
        var states = new Queue<string>(["Running", "Running"]);
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.PathAndQuery == "/1.0/instances/wf-abc/state"
                ? InstanceState(states.Dequeue())
                : null)
            .Route(r => r.Method == HttpMethod.Put ? AsyncOperation("/1.0/operations/op-1") : null)
            .Route(_ => OperationWait("Failure", err: "stop timed out"));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.StopAsync("wf-abc", CancellationToken.None));
    }

    [Fact]
    public async Task Stop_throws_on_an_unexpected_status()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.ServiceUnavailable, "daemon down"));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.StopAsync("wf-abc", CancellationToken.None));
    }

    [Fact]
    public async Task Delete_awaits_the_delete_operation()
    {
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Delete && r.RequestUri!.PathAndQuery == "/1.0/instances/wf-abc"
                ? AsyncOperation("/1.0/operations/op-1")
                : null)
            .Route(_ => OperationWait("Success"));
        var client = Client(handler);

        Assert.True(await client.DeleteAsync("wf-abc", CancellationToken.None));
    }

    [Fact]
    public async Task Delete_maps_a_gone_vm_to_true()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            Json(HttpStatusCode.NotFound, """{"type":"error","error":"not found","error_code":404}"""));
        var client = Client(handler);

        Assert.True(await client.DeleteAsync("wf-abc", CancellationToken.None));
    }

    [Fact]
    public async Task Delete_throws_on_an_unexpected_status()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.ServiceUnavailable, "daemon down"));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.DeleteAsync("wf-abc", CancellationToken.None));
    }

    [Fact]
    public async Task AttachDevice_patches_the_device_onto_the_vm()
    {
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Patch && r.RequestUri!.PathAndQuery == "/1.0/instances/wf-abc"
                ? SyncEnvelope("{}")
                : null);
        var client = Client(handler);

        await client.AttachDeviceAsync("wf-abc", ProxyDevice, CancellationToken.None);

        var patch = handler.Requests.Single(r => r.Method == HttpMethod.Patch);
        using var body = JsonDocument.Parse(patch.Body);
        var device = body.RootElement.GetProperty("devices").GetProperty("docker-daemon");
        Assert.Equal("proxy", device.GetProperty("type").GetString());
        Assert.Equal("tcp:127.0.0.1:23751", device.GetProperty("listen").GetString());
        Assert.Equal("tcp:127.0.0.1:2375", device.GetProperty("connect").GetString());
        // VM instances support NAT-mode proxies only (discovered in the incus smoke)
        Assert.Equal("true", device.GetProperty("nat").GetString());
    }

    [Fact]
    public async Task A_nic_device_carries_its_static_address()
    {
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Patch && r.RequestUri!.PathAndQuery == "/1.0/instances/wf-abc"
                ? SyncEnvelope("{}")
                : null);
        var client = Client(handler);

        await client.AttachDeviceAsync("wf-abc", new VmNicDevice("eth0", "incusbr0", "10.154.34.150"), CancellationToken.None);

        var patch = handler.Requests.Single(r => r.Method == HttpMethod.Patch);
        using var body = JsonDocument.Parse(patch.Body);
        var device = body.RootElement.GetProperty("devices").GetProperty("eth0");
        Assert.Equal("nic", device.GetProperty("type").GetString());
        Assert.Equal("bridged", device.GetProperty("nictype").GetString());
        Assert.Equal("incusbr0", device.GetProperty("parent").GetString());
        Assert.Equal("10.154.34.150", device.GetProperty("ipv4.address").GetString());
    }

    [Fact]
    public async Task AttachDevice_throws_when_the_vm_is_gone()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            Json(HttpStatusCode.NotFound, """{"type":"error","error":"not found","error_code":404}"""));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.AttachDeviceAsync("wf-abc", ProxyDevice, CancellationToken.None));
    }

    [Fact]
    public async Task AttachDevice_throws_on_an_unexpected_status()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.ServiceUnavailable, "daemon down"));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.AttachDeviceAsync("wf-abc", ProxyDevice, CancellationToken.None));
    }

    [Fact]
    public async Task GetVmState_throws_on_an_unexpected_status()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.ServiceUnavailable, "daemon down"));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.GetVmStateAsync("wf-abc", CancellationToken.None));
    }

    [Fact]
    public async Task ListVms_parses_the_instance_urls_into_names()
    {
        var handler = new FakeIncusHandler().Route(_ => SyncEnvelope(
            """["/1.0/instances/pi-vm-abc","/1.0/instances/pi-vm-def"]"""));
        var client = Client(handler);

        var names = await client.ListVmsAsync(CancellationToken.None);

        Assert.Equal(["pi-vm-abc", "pi-vm-def"], names);
        Assert.Equal("/1.0/instances?type=virtual-machine", handler.Requests[0].PathAndQuery);
    }

    [Fact]
    public async Task ListVms_strips_the_project_param_the_daemon_echoes_into_the_urls()
    {
        // the scoped transport makes the daemon answer with project-carrying URLs
        // (observed against the real daemon); the name must stay a name — the orphan
        // reap and the port allocation parse the Workflow GUID out of it
        var handler = new FakeIncusHandler().Route(_ => SyncEnvelope(
            """["/1.0/instances/pi-vm-abc?project=azh"]"""));
        var client = Client(handler);

        var names = await client.ListVmsAsync(CancellationToken.None);

        Assert.Equal(["pi-vm-abc"], names);
    }

    [Fact]
    public async Task ListVms_throws_on_an_unexpected_status()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.ServiceUnavailable, "daemon down"));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.ListVmsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetInstanceDevices_returns_the_devices_block()
    {
        var handler = new FakeIncusHandler().Route(_ => SyncEnvelope(
            """{"name":"pi-vm-x","devices":{"docker-daemon":{"type":"proxy","listen":"tcp:10.154.34.1:23751","connect":"tcp:10.154.34.20:2375","nat":"true"},"eth0":{"type":"nic","ipv4.address":"10.154.34.20"}}}"""));
        var client = Client(handler);

        var devices = await client.GetInstanceDevicesAsync("pi-vm-x", CancellationToken.None);

        Assert.NotNull(devices);
        Assert.Equal("tcp:10.154.34.1:23751", devices["docker-daemon"]["listen"]);
        Assert.Equal("nic", devices["eth0"]["type"]);
    }

    [Fact]
    public async Task GetInstanceDevices_maps_a_gone_vm_to_null()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            Json(HttpStatusCode.NotFound, """{"type":"error","error":"not found","error_code":404}"""));
        var client = Client(handler);

        Assert.Null(await client.GetInstanceDevicesAsync("pi-vm-x", CancellationToken.None));
    }

    [Fact]
    public async Task GetInstanceDevices_throws_on_an_unexpected_status()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.ServiceUnavailable, "daemon down"));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.GetInstanceDevicesAsync("pi-vm-x", CancellationToken.None));
    }

    // ---- the VM file plane + exec (ticket #85: the daemon-config ensure) ----

    [Fact]
    public async Task PushFile_waits_out_the_vm_agent_boot_and_retries()
    {
        // observed against the real daemon: right after the start beat reports Running, the
        // VM agent is not listening yet — the files/exec plane answers 500 "VM agent isn't
        // currently running". The daemon-config ensure must wait it out (the agent boot is
        // part of "started"), not fail the provisioning beat.
        var pushes = new Queue<HttpResponseMessage>([
            Json(HttpStatusCode.InternalServerError,
                """{"type":"error","error":"VM agent isn't currently running","error_code":500}"""),
            SyncEnvelope("{}"),
        ]);
        var handler = new FakeIncusHandler().Route(_ => pushes.Dequeue());
        var client = Client(handler);

        await client.PushFileAsync("pi-vm-x", "/etc/docker/daemon.json", "{\"a\": 1}", CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count); // the retry landed on the same call, not the caller's beat
    }

    [Fact]
    public async Task PushFile_still_throws_when_the_agent_never_comes_up()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            Json(HttpStatusCode.InternalServerError,
                """{"type":"error","error":"VM agent isn't currently running","error_code":500}"""));
        var client = Client(handler, agentBootTimeoutMs: 100); // a short ceiling keeps the test fast

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.PushFileAsync("pi-vm-x", "/etc/docker/daemon.json", "{}", CancellationToken.None));
    }

    [Fact]
    public async Task ReadFile_returns_the_daemons_raw_content()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"registry-mirrors": []}""", Encoding.UTF8, "application/octet-stream"),
            });
        var client = Client(handler);

        var content = await client.ReadFileAsync("pi-vm-x", "/etc/docker/daemon.json", CancellationToken.None);

        Assert.Equal("""{"registry-mirrors": []}""", content);
        Assert.Equal("/1.0/instances/pi-vm-x/files?path=%2Fetc%2Fdocker%2Fdaemon.json", handler.Requests[0].PathAndQuery);
    }

    [Fact]
    public async Task ReadFile_maps_404_to_absent()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            Json(HttpStatusCode.NotFound, """{"type":"error","error":"not found","error_code":404}"""));
        var client = Client(handler);

        Assert.Null(await client.ReadFileAsync("pi-vm-x", "/etc/docker/daemon.json", CancellationToken.None));
    }

    [Fact]
    public async Task ReadFile_throws_on_an_unexpected_status()
    {
        var handler = new FakeIncusHandler().Route(_ => Json(HttpStatusCode.ServiceUnavailable, "daemon down"));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.ReadFileAsync("pi-vm-x", "/etc/docker/daemon.json", CancellationToken.None));
    }

    [Fact]
    public async Task PushFile_posts_the_content_as_octet_stream_at_the_path()
    {
        var handler = new FakeIncusHandler().Route(_ => SyncEnvelope("{}"));
        var client = Client(handler);

        await client.PushFileAsync("pi-vm-x", "/etc/docker/daemon.json", "{\"a\": 1}", CancellationToken.None);

        var push = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, push.Method);
        Assert.Equal("/1.0/instances/pi-vm-x/files?path=%2Fetc%2Fdocker%2Fdaemon.json", push.PathAndQuery);
        Assert.Equal("{\"a\": 1}", push.Body);
    }

    [Fact]
    public async Task CreateDirectory_posts_a_directory_request()
    {
        var handler = new FakeIncusHandler().Route(_ => SyncEnvelope("{}"));
        var client = Client(handler);

        await client.CreateDirectoryAsync("pi-vm-x", "/etc/systemd/system/docker.service.d", null, null, null, CancellationToken.None);

        var mkdir = Assert.Single(handler.Requests);
        Assert.Equal("/1.0/instances/pi-vm-x/files?path=%2Fetc%2Fsystemd%2Fsystem%2Fdocker.service.d", mkdir.PathAndQuery);
        Assert.DoesNotContain(mkdir.Headers, h => h.Key.StartsWith("X-Incus-") && h.Key != "X-Incus-type");
    }

    [Fact]
    public async Task CreateDirectory_carries_the_ownership_headers()
    {
        var handler = new FakeIncusHandler().Route(_ => SyncEnvelope("{}"));
        var client = Client(handler);

        await client.CreateDirectoryAsync("pi-vm-x", "/var/lib/pi-agent/workspaces/run-x", 1000, 1000, "0755", CancellationToken.None);

        var mkdir = Assert.Single(handler.Requests);
        Assert.Equal(["1000"], mkdir.Headers["X-Incus-uid"]);
        Assert.Equal(["1000"], mkdir.Headers["X-Incus-gid"]);
        Assert.Equal(["0755"], mkdir.Headers["X-Incus-mode"]);
    }

    [Fact]
    public async Task Exec_posts_the_command_and_awaits_the_operation()
    {
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/exec")
                ? AsyncOperation("/1.0/operations/op-exec")
                : null)
            .Route(r => r.RequestUri!.PathAndQuery == "/1.0/operations/op-exec/wait?timeout=600"
                ? OperationWait("Success")
                : null);
        var client = Client(handler);

        await client.ExecAsync("pi-vm-x", ["systemctl", "restart", "docker"], CancellationToken.None);

        var exec = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        using var body = JsonDocument.Parse(exec.Body);
        Assert.Equal(new[] { "systemctl", "restart", "docker" },
            body.RootElement.GetProperty("command").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.False(body.RootElement.GetProperty("wait-for-websocket").GetBoolean());
        Assert.Contains(handler.Requests, r => r.PathAndQuery == "/1.0/operations/op-exec/wait?timeout=600");
    }

    [Fact]
    public async Task Exec_throws_when_the_operation_fails()
    {
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/exec")
                ? AsyncOperation("/1.0/operations/op-exec")
                : null)
            .Route(r => r.RequestUri!.PathAndQuery == "/1.0/operations/op-exec/wait?timeout=600"
                ? OperationWait("Failure", "command failed")
                : null);
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.ExecAsync("pi-vm-x", ["false"], CancellationToken.None));
    }

    [Fact]
    public async Task Exec_throws_on_a_gone_vm()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            Json(HttpStatusCode.NotFound, """{"type":"error","error":"not found","error_code":404}"""));
        var client = Client(handler);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => client.ExecAsync("pi-vm-x", ["true"], CancellationToken.None));
    }
}
