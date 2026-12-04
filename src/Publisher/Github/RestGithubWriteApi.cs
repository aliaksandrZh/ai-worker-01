using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PiAgent.Events;
using PiAgent.Platform.GitHub;

namespace PiAgent.Publisher.Github;

/// <summary>
/// The production GitHub write adapter: REST for comments, PRs and status labels
/// (docs/publisher.md — the only label writes are the Status vocabulary + the
/// awaiting-user overlay). Failure classification follows docs/publisher.md —
/// 5xx/transport/rate-limit are transient; gone/permission/validation are permanent.
/// </summary>
public sealed class RestGithubWriteApi(HttpClient httpClient, string pat) : IGithubWriteApi
{
    private const string GraphqlUrl = "https://api.github.com/graphql";

    public async Task<long> CreateCommentAsync(PublishComment evt, CancellationToken ct)
    {
        var json = await SendAsync(HttpMethod.Post,
            $"repos/{evt.Owner}/{evt.Repo}/issues/{evt.EntityNumber}/comments",
            new JsonObject { ["body"] = evt.Body }, ct);
        return (long)json!["id"]!;
    }

    /// <summary>
    /// Create-or-get: a second round pushes the same workflow.AgentBranch (the agent profile's
    /// branch rules: "a push to the same branch updates the same PR"), so GitHub answers 422 "a pull request
    /// already exists for this head and base". That is not a failure of intent — resolve the open
    /// PR by head and return it. A plain invalid-head 422 (branch truly absent) still fails
    /// permanently. Submission race: two creates for one head resolve to the same PR either way.
    /// Returns the PR's <c>number</c> (the repository-wide number reviews post against),
    /// not the object id.
    /// </summary>
    public async Task<long> CreateOrUpdatePrAsync(PublishPr evt, CancellationToken ct)
    {
        if (evt.Kind is PublishPrKind.Update && evt.PrNumber is { } pr)
        {
            await SendAsync(HttpMethod.Patch, $"repos/{evt.Owner}/{evt.Repo}/pulls/{pr}",
                new JsonObject
                {
                    ["title"] = evt.Title,
                    ["body"] = evt.Body,
                }, ct);
            return pr;
        }

        try
        {
            var created = await SendAsync(HttpMethod.Post, $"repos/{evt.Owner}/{evt.Repo}/pulls",
                new JsonObject
                {
                    ["title"] = evt.Title,
                    ["body"] = evt.Body,
                    ["head"] = evt.HeadBranch,
                    ["base"] = evt.BaseBranch,
                }, ct);
            return (long)created!["number"]!;
        }
        catch (GithubPermanentException ex) when (ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return await FindOpenPrByHeadAsync(evt.Owner, evt.Repo, evt.HeadBranch, ct)
                ?? throw new GithubPermanentException(
                    $"github {evt.Owner}/{evt.Repo}: 422 already-exists but no open PR found for head {evt.HeadBranch}");
        }
    }

    /// <summary>
    /// One atomic label mutation: add posts the label, remove deletes it. Deleting an
    /// absent label answers 404 — the removal intent is already satisfied, so that exact
    /// outcome succeeds (a gone issue fails permanently either way).
    /// </summary>
    public async Task<long> SetLabelAsync(PublishLabel evt, CancellationToken ct)
    {
        if (evt.Remove)
        {
            try
            {
                await SendAsync(HttpMethod.Delete,
                    $"repos/{evt.Owner}/{evt.Repo}/issues/{evt.EntityNumber}/labels/{evt.Label}", null, ct);
            }
            catch (GithubPermanentException ex) when (ex.Message.Contains("[404]", StringComparison.Ordinal))
            {
                // label absent — the desired end state
            }
        }
        else
        {
            await SendAsync(HttpMethod.Post,
                $"repos/{evt.Owner}/{evt.Repo}/issues/{evt.EntityNumber}/labels",
                new JsonObject { ["labels"] = new JsonArray(evt.Label) }, ct);
        }

        return 0;
    }

    private async Task<long?> FindOpenPrByHeadAsync(string owner, string repo, string headBranch, CancellationToken ct)
    {
        var existing = await SendAsync(HttpMethod.Get,
            $"repos/{owner}/{repo}/pulls?head={owner}:{headBranch}&state=open", null, ct);
        return existing is JsonArray list && list.Count > 0 && list[0] is { } openPr
            ? (long)openPr!["number"]!
            : null;
    }

    private async Task<JsonNode> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, $"https://api.github.com/{path}");
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await httpClient.SendAsync(request, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);

        if (response.IsSuccessStatusCode)
        {
            // a success without a body (204 No Content — label writes) carries nothing to parse
            return string.IsNullOrWhiteSpace(raw)
                ? new JsonObject()
                : JsonNode.Parse(raw) ?? throw new GithubPermanentException($"github returned empty body for {path}");
        }

        throw Classify(response, raw, path);
    }

    private async Task<JsonNode> GraphqlAsync(JsonObject payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GraphqlUrl);
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await httpClient.SendAsync(request, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
            throw Classify(response, raw, "graphql");

        var json = JsonNode.Parse(raw)!;
        if (json["errors"] is { } errors)
            throw new GithubPermanentException($"graphql errors: {errors.ToJsonString()}");
        return json;
    }

    private Exception Classify(HttpResponseMessage response, string raw, string where)
    {
        var detail = GitHubHttp.Redact(raw, pat);
        var status = (int)response.StatusCode;

        if (status is 404 or 422 or 401)
            return new GithubPermanentException($"github {where} [{status}]: {detail}");
        if (status == 403 && GitHubHttp.Remaining(response) == 0)
            return new GithubTransientException(
                $"github {where} [403] rate limit exhausted: {detail}", GitHubHttp.RetryAfter(response));
        if (status == 403 && GitHubHttp.RetryAfter(response) is { } secondary)
            return new GithubTransientException($"github {where} [403] secondary rate limit: {detail}", secondary);
        if (status is 403)
            return new GithubPermanentException($"github {where} [403] forbidden: {detail}");
        if (status is >= 500 or 408 or 429)
            return new GithubTransientException($"github {where} [{status}]: {detail}");

        return new GithubPermanentException($"github {where} [{status}]: {detail}");
    }
}
