using System.Net;
using PiAgent.Events;
using PiAgent.Tests.Postgres;
using PiAgent.Publisher;
using PiAgent.Publisher.Github;
using Xunit;

namespace PiAgent.Events.Tests;

/// <summary>
/// The production GitHub write adapter: comments and Status labels only (T3 — the PR
/// publication paths left with the Publisher's PR machinery); label writes key-once.
/// </summary>
public sealed class RestGithubWriteApiTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
        response.Headers.Add("X-RateLimit-Remaining", "4999");
        return response;
    }

    [Fact]
    public async Task A_label_add_posts_the_label_on_the_issue()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.NoContent, ""));
        var api = new RestGithubWriteApi(new HttpClient(handler), "pat");

        await api.SetLabelAsync(Label(remove: false), CancellationToken.None);

        var add = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, add.Method);
        Assert.Equal("/repos/o/r/issues/27/labels", add.RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task A_label_remove_deletes_the_label_from_the_issue()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.NoContent, ""));
        var api = new RestGithubWriteApi(new HttpClient(handler), "pat");

        await api.SetLabelAsync(Label(remove: true), CancellationToken.None);

        var remove = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, remove.Method);
        Assert.Equal("/repos/o/r/issues/27/labels/implementing", remove.RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task A_404_on_a_label_remove_is_the_desired_end_state_not_a_failure()
    {
        // the overlay or a stale status label is often already gone: deleting an absent
        // label answers 404, but the removal intent is already satisfied — succeed
        var handler = new StubHandler(_ => Json(HttpStatusCode.NotFound,
            """{"message":"Label does not exist"}"""));
        var api = new RestGithubWriteApi(new HttpClient(handler), "pat");

        await api.SetLabelAsync(Label(remove: true), CancellationToken.None);

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A_404_on_a_label_add_stays_permanent()
    {
        // a gone issue cannot take labels at all — retrying cannot succeed
        var handler = new StubHandler(_ => Json(HttpStatusCode.NotFound,
            """{"message":"Not Found"}"""));
        var api = new RestGithubWriteApi(new HttpClient(handler), "pat");

        await Assert.ThrowsAsync<GithubPermanentException>(
            () => api.SetLabelAsync(Label(remove: false), CancellationToken.None));
    }

    private static PublishLabel Label(bool remove) => new()
    {
        Owner = "o", Repo = "r", EntityNumber = 27, WorkflowId = TestWorkflowIds.For(1), RunId = 1,
        IdempotencyKey = "label:1:1:add:implementing", Label = "implementing", Remove = remove,
    };

}
