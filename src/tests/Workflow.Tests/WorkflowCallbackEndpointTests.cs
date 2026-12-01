using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Events.Postgres;
using PiAgent.RunWorker;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// Exercises the real Bridge callback HTTP endpoint and PostgreSQL EventLog.
/// The run registry row is seeded as a provisioned Run; no agent or Docker daemon starts.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowCallbackEndpointTests : IAsyncLifetime
{
    private const string RunToken = "workflow-callback-test-token";
    private const long RunId = 7;

    private readonly PostgresFixture _fx;
    private WebApplication? _app;
    private HttpClient? _client;

    public WorkflowCallbackEndpointTests(PostgresFixture fx)
    {
        _fx = fx;
    }

    public async Task InitializeAsync()
    {
        await using (var command = _fx.DataSource.CreateCommand("""
            TRUNCATE TABLE
                events,
                dead_letter,
                publish_marker,
                run_container,
                orch_run,
                orch_task,
                orch_workflow
            RESTART IDENTITY CASCADE
            """))
        {
            await command.ExecuteNonQueryAsync();
        }

        await _fx.SeedCorrelationAsync(workflowId: 2, taskId: 3, runId: RunId);

        await using (var update = _fx.DataSource.CreateCommand("""
            UPDATE orch_run
            SET status = 'processing',
                input = @input::jsonb
            WHERE id = @run
            """))
        {
            update.Parameters.AddWithValue("run", RunId);
            update.Parameters.AddWithValue("input", """
                {
                  "owner": "workflow-tests",
                  "repo": "fixture",
                  "itemNumber": 1,
                  "prNumber": null,
                  "command": "/plan",
                  "planCommentId": 10,
                  "profile": "planner",
                  "agentBranch": null,
                  "defaultBranch": "main",
                  "reviewHeadSha": null,
                  "sessionId": "session-7"
                }
                """);
            await update.ExecuteNonQueryAsync();
        }

        await using (var insert = _fx.DataSource.CreateCommand("""
            INSERT INTO run_container (run_id, container_id, callback_token, workflow_id, started_at)
            VALUES (@run, 'fake-container-7', @token, 2, now())
            """))
        {
            insert.Parameters.AddWithValue("run", RunId);
            insert.Parameters.AddWithValue("token", RunToken);
            await insert.ExecuteNonQueryAsync();
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["EventLog:PollIntervalSeconds"] = "1",
            ["EventLog:VisibilityTimeoutSeconds"] = "30",
            ["EventLog:MaxAttempts"] = "3",
            ["EventLog:Batch"] = "10",
        });
        builder.Services.AddEventLog(builder.Configuration);
        WorkflowTestServices.UseSharedEventLog(builder.Services, _fx);
        WorkflowTestServices.UseSharedRunRegistry(builder.Services, _fx);

        _app = builder.Build();
        _app.MapAgentEventsEndpoint(
            _app.Services.GetRequiredService<RunRegistryStore>(),
            _app.Services.GetRequiredService<IEventLog>());

        await _app.StartAsync();

        var address = _app.Services
            .GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        _client = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is null)
            return;

        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }

    [Fact]
    public async Task Valid_callback_is_accepted_and_duplicate_event_id_is_deduplicated()
    {
        var payload = new
        {
            route = "tool",
            body = new
            {
                eventId = "bridge-tool-call-1",
                sessionId = "session-7",
                toolName = "save_plan",
                args = new
                {
                    goals = "Exercise callback ingestion",
                    scope = "HTTP endpoint",
                    acceptanceCriteria = "One EventLog row",
                    steps = new[] { "Post callback", "Retry callback" },
                },
            },
        };

        using var first = await PostCallbackAsync(payload, RunToken);
        using var duplicate = await PostCallbackAsync(payload, RunToken);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, duplicate.StatusCode);

        var callback = Assert.Single((await _fx.AppendedAsync()).OfType<AgentCallback>());
        Assert.Equal(RunId, callback.RunId);
        Assert.Equal(2, callback.WorkflowId);
        Assert.Equal(3, callback.TaskId);
        Assert.Equal("tool", callback.Route);
        Assert.Equal("bridge-tool-call-1", callback.EventId);
        Assert.Contains("save_plan", callback.Body);
    }

    [Fact]
    public async Task Missing_invalid_and_finished_run_tokens_are_rejected()
    {
        var payload = new
        {
            route = "completed",
            body = new { eventId = "bridge-terminal-1", sessionId = "session-7" },
        };

        using var missing = await PostCallbackAsync(payload, token: null);
        using var invalid = await PostCallbackAsync(payload, "invalid-token");

        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);

        await using (var finish = _fx.DataSource.CreateCommand(
            "UPDATE run_container SET finished_at = now() WHERE run_id = @run"))
        {
            finish.Parameters.AddWithValue("run", RunId);
            await finish.ExecuteNonQueryAsync();
        }

        using var finished = await PostCallbackAsync(payload, RunToken);
        Assert.Equal(HttpStatusCode.Unauthorized, finished.StatusCode);
        Assert.Empty((await _fx.AppendedAsync()).OfType<AgentCallback>());
    }

    private async Task<HttpResponseMessage> PostCallbackAsync(object payload, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/events")
        {
            Content = JsonContent.Create(payload),
        };

        if (token is not null)
            request.Headers.Add("X-Run-Token", token);

        return await _client!.SendAsync(request);
    }
}
