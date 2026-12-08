using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using PiAgent.Platform.Config;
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

    // the seeded Workflow GUID (ADR-0010): the fixture seeds a deterministic test uuid
    private static readonly Guid WorkflowId = new("00000000-0000-0000-0000-000000000002");

    private readonly PostgresFixture _fx;
    private string? _configRoot;
    private WebApplication? _app;
    private HttpClient? _client;

    public WorkflowCallbackEndpointTests(PostgresFixture fx)
    {
        _fx = fx;
    }

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();

        await _fx.SeedCorrelationAsync(workflowId: 2, runId: RunId);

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
                  "command": "/start",
                  "profile": "azh-worker",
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
            VALUES (@run, 'fake-container-7', @token, @workflow, now())
            """))
        {
            insert.Parameters.AddWithValue("workflow", WorkflowId);
            insert.Parameters.AddWithValue("run", RunId);
            insert.Parameters.AddWithValue("token", RunToken);
            await insert.ExecuteNonQueryAsync();
        }

        // the EventLog delivery tuning comes from the settings file (ADR-0011)
        var configRoot = Path.Combine(
            Path.GetTempPath(), "pi-agent-workflow-callback-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(configRoot);
        await File.WriteAllTextAsync(Path.Combine(configRoot, "settings.json"), """
            {
              "EventLog": {
                "PollIntervalSeconds": 1,
                "VisibilityTimeoutSeconds": 30,
                "MaxAttempts": 3,
                "Batch": 10
              }
            }
            """);
        _configRoot = configRoot;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddSettingsFile(configRoot);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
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
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }

        if (_configRoot is not null && Directory.Exists(_configRoot))
            Directory.Delete(_configRoot, recursive: true);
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
                toolName = "report_progress",
                args = new
                {
                    status = "implementing",
                    note = "Exercise callback ingestion",
                },
            },
        };

        using var first = await PostCallbackAsync(payload, RunToken);
        using var duplicate = await PostCallbackAsync(payload, RunToken);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, duplicate.StatusCode);

        var callback = Assert.Single((await _fx.AppendedAsync()).OfType<AgentCallback>());
        Assert.Equal(RunId, callback.RunId);
        Assert.Equal(TestWorkflowIds.Two, callback.WorkflowId);
        Assert.Equal("tool", callback.Route);
        Assert.Equal("bridge-tool-call-1", callback.EventId);
        Assert.Contains("report_progress", callback.Body);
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
