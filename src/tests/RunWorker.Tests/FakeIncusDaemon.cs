using System.Net;
using System.Text;

namespace PiAgent.RunWorker.Tests;

/// <summary>Shared fake-Incus-daemon plumbing: response envelopes the Incus REST API would
/// send over the (retired) unix socket or the hardened TLS transport, and a routing fake
/// handler. Prior art: the fake docker handler
/// in DockerProvisioningClientTests.</summary>
internal static class IncusResponses
{
    internal static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        var message = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        return message;
    }

    internal static HttpResponseMessage SyncEnvelope(string metadataJson) => Json(HttpStatusCode.OK,
        $$"""{"type":"sync","status":"Success","status_code":200,"metadata":{{metadataJson}}}""");

    internal static HttpResponseMessage AsyncOperation(string operationUrl) => Json(HttpStatusCode.Accepted,
        $$"""{"type":"async","status":"OK","status_code":100,"operation":"{{operationUrl}}"}""");

    internal static HttpResponseMessage OperationWait(string status, string err = "") => SyncEnvelope(
        $$"""{"status":"{{status}}","status_code":{{(status == "Success" ? 200 : 400)}},"err":"{{err}}"}""");

    internal static HttpResponseMessage InstanceState(string state) => SyncEnvelope(
        $$"""{"status":"{{state}}","status_code":{{(state == "Running" ? 103 : 102)}}}""");
}

/// <summary>A request snapshot: HttpClient disposes request content after sending, so the
/// body is captured eagerly, inside the handler.</summary>
internal sealed record RecordedRequest(
    HttpMethod Method, string PathAndQuery, string Body, Uri? RequestUri,
    IReadOnlyDictionary<string, IEnumerable<string>> Headers);

/// <summary>A fake Incus daemon: requests are routed through predicates in registration
/// order; an unrouted request fails the test loudly instead of faking a response.</summary>
internal sealed class FakeIncusHandler : HttpMessageHandler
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
            request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken),
            request.RequestUri,
            request.Headers.ToDictionary(h => h.Key, h => h.Value)));
        var response = _routes.Select(route => route(request)).FirstOrDefault(matched => matched is not null);
        if (response is null)
            throw new InvalidOperationException($"unrouted request: {request.Method} {request.RequestUri}");
        return response;
    }
}
