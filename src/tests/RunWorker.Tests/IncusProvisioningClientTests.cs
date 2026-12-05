using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PiAgent.RunWorker.Incus;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The IncusProvisioningClient's raw-API status mapping over a fake HTTP handler (the same
/// raw-HTTP surface as the unix socket, no Incus daemon): 200/sync → the mapped outcome,
/// 404 → already-gone, 409 → the caller's collision policy, anything else keeps the
/// failure semantics (IncusProvisioningException). Prior art: DockerProvisioningClientTests.
/// </summary>
public sealed class IncusProvisioningClientTests
{
    private static IncusProvisioningClient Client(FakeIncusHandler handler) =>
        new(new HttpClient(handler), NullLogger<IncusProvisioningClient>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        var message = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        return message;
    }

    private static HttpResponseMessage SyncEnvelope(string metadataJson) => Json(HttpStatusCode.OK,
        $$"""{"type":"sync","status":"Success","status_code":200,"metadata":{{metadataJson}}}""");

    private static HttpResponseMessage AsyncOperation(string operationUrl) => Json(HttpStatusCode.Accepted,
        $$"""{"type":"async","status":"OK","status_code":100,"operation":"{{operationUrl}}"}""");

    private static HttpResponseMessage OperationWait(string status, string err = "") => SyncEnvelope(
        $$"""{"status":"{{status}}","status_code":{{(status == "Success" ? 200 : 400)}},"err":"{{err}}"}""");

    private static HttpResponseMessage InstanceState(string state) => SyncEnvelope(
        $$"""{"status":"{{state}}","status_code":{{(state == "Running" ? 103 : 102)}}}""");

    /// <summary>A request snapshot: HttpClient disposes request content after sending, so the
    /// body is captured eagerly, inside the handler.</summary>
    private sealed record RecordedRequest(HttpMethod Method, string PathAndQuery, string Body);

    /// <summary>A fake Incus daemon: requests are routed through predicates in registration
    /// order; an unrouted request fails the test loudly instead of faking a response.</summary>
    private sealed class FakeIncusHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = new();
        private readonly List<Func<HttpRequestMessage, HttpResponseMessage?>> _routes = [];

        public FakeIncusHandler Route(Func<HttpRequestMessage, HttpResponseMessage?> route)
        {
            _routes.Add(route);
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!.PathAndQuery,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            var response = _routes.Select(route => route(request)).FirstOrDefault(matched => matched is not null);
            if (response is null)
                throw new InvalidOperationException($"unrouted request: {request.Method} {request.RequestUri}");
            return response;
        }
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
    public async Task CreateAsync_treats_409_as_already_created()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            Json(HttpStatusCode.Conflict, """{"type":"error","error":"already exists","error_code":409}"""));
        var client = Client(handler);

        await client.CreateAsync(new VmPlan("wf-abc", "sha256:base-image", [ProxyDevice, RunTreeDevice]), CancellationToken.None);

        Assert.Single(handler.Requests); // no delete/recreate churn: the VM holds no authoritative state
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
}
