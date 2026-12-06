using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using PiAgent.RunWorker.Docker;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The DockerProvisioningClient's image-inspect mapping over a fake HTTP handler (the same
/// raw-HTTP surface as the unix socket, no daemon): 200 → the image exists, 404 → it does
/// not, anything else keeps the existing failure semantics (DockerProvisioningException).
/// </summary>
public sealed class DockerProvisioningClientTests
{
    private static DockerProvisioningClient Client(HttpResponseMessage response, List<HttpRequestMessage>? requests = null) =>
        new(
            new HttpClient(new FakeHandler(_ => response) { Requests = requests }),
            NullLogger<DockerProvisioningClient>.Instance);

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage>? Requests { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests?.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task ImageExists_maps_200_to_true()
    {
        var requests = new List<HttpRequestMessage>();
        var client = Client(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"Id":"sha256:abc"}"""),
        }, requests);

        Assert.True(await client.ImageExistsAsync("agent-testing:latest", CancellationToken.None));
        Assert.Equal("/images/agent-testing:latest/json", requests[0].RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task ImageExists_maps_404_to_false()
    {
        var client = Client(new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("no such image"),
        });

        Assert.False(await client.ImageExistsAsync("agent-testing:latest", CancellationToken.None));
    }

    [Fact]
    public async Task ImageExists_throws_on_an_unexpected_status()
    {
        var client = Client(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("daemon down"),
        });

        await Assert.ThrowsAsync<DockerProvisioningException>(
            () => client.ImageExistsAsync("agent-testing:latest", CancellationToken.None));
    }

    // ---- the mirror pull (incus mode, ticket #85's delivery decision): the Engine API does
    // NOT pull at container create (observed: every incus Run died at create 404 with the
    // mirror configured and the image present in the registry) — a missing image is pulled
    // explicitly, then the create retries once

    private static HttpResponseMessage CreateResponse(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private static HttpResponseMessage PullStream(params string[] lines) =>
        CreateResponse(HttpStatusCode.OK, string.Join("\n", lines));

    private static ContainerPlan Plan() => new(
        Name: "pi-session-1", Image: "agent-testing:latest",
        Env: [], Binds: [], Labels: new Dictionary<string, string>(),
        Cpus: null, MemoryBytes: null, Network: "pi-agent-net");

    private static async Task<(DockerProvisioningClient Client, List<HttpRequestMessage> Requests, Queue<HttpResponseMessage> Responses)> Sequenced(
        params HttpResponseMessage[] responses)
    {
        var requests = new List<HttpRequestMessage>();
        var queue = new Queue<HttpResponseMessage>(responses);
        var handler = new FakeHandler(_ => queue.Dequeue()) { Requests = requests };
        return (new(new HttpClient(handler), NullLogger<DockerProvisioningClient>.Instance), requests, queue);
    }

    [Fact]
    public async Task CreateContainer_pulls_a_missing_image_then_recreates()
    {
        var (client, requests, _) = await Sequenced(
            CreateResponse(HttpStatusCode.NotFound, """{"message":"No such image: agent-testing:latest"}"""),
            PullStream("""{"status":"Pulling from library/agent-testing"}""", """{"status":"Downloaded newer image for agent-testing:latest"}"""),
            CreateResponse(HttpStatusCode.OK, """{"Id":"sha256:abc"}"""));

        var id = await client.CreateContainerAsync(Plan(), CancellationToken.None);

        Assert.Equal("sha256:abc", id);
        Assert.Equal(3, requests.Count);
        Assert.Equal("/containers/create?name=pi-session-1", requests[0].RequestUri!.PathAndQuery);
        Assert.Equal("/images/create?fromImage=agent-testing&tag=latest", requests[1].RequestUri!.PathAndQuery);
        Assert.Equal(HttpMethod.Post, requests[1].Method);
    }

    [Fact]
    public async Task CreateContainer_throws_when_the_pull_fails_and_does_not_recreate()
    {
        var (client, requests, _) = await Sequenced(
            CreateResponse(HttpStatusCode.NotFound, """{"message":"No such image: agent-testing:latest"}"""),
            PullStream("""{"status":"Pulling from library/agent-testing"}""", """{"error":"pull access denied for agent-testing"}"""));

        var exception = await Assert.ThrowsAsync<DockerProvisioningException>(
            () => client.CreateContainerAsync(Plan(), CancellationToken.None));

        Assert.Contains("pull access denied", exception.Message);
        Assert.Equal(2, requests.Count); // no second create after a failed pull
    }

    [Fact]
    public async Task CreateContainer_throws_when_the_image_is_still_missing_after_the_pull()
    {
        var (client, requests, _) = await Sequenced(
            CreateResponse(HttpStatusCode.NotFound, """{"message":"No such image: agent-testing:latest"}"""),
            PullStream("""{"status":"Downloaded newer image"}"""),
            CreateResponse(HttpStatusCode.NotFound, """{"message":"No such image: agent-testing:latest"}"""));

        var exception = await Assert.ThrowsAsync<DockerProvisioningException>(
            () => client.CreateContainerAsync(Plan(), CancellationToken.None));

        Assert.Contains("docker create 'pi-session-1' answered 404", exception.Message);
        Assert.Equal(3, requests.Count);
    }
}
