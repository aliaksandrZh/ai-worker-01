using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.GithubSync;
using PiAgent.Orchestration;
using PiAgent.Orchestration.State;
using PiAgent.Persistence;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// Exercises the production GithubSync hosted worker and Orchestrator consumers.
/// GitHub reads are deterministic and in-memory; no API calls or credentials are used.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowGithubSyncPipelineTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);
    private readonly PostgresFixture _fx;
    private readonly RecordingGithubReadApi _github = new();
    private readonly string _configRoot = Path.Combine(
        Path.GetTempPath(), "pi-agent-workflow-sync-tests", Guid.NewGuid().ToString("N"));
    private IHost? _host;

    public WorkflowGithubSyncPipelineTests(PostgresFixture fx)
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

        Directory.CreateDirectory(_configRoot);
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "system.json"), """
            {
              "github": {
                "bot_login": "workflow-bot"
              }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "repositories.json"), """
            {
              "repositories": [
                {
                  "owner": "workflow-tests",
                  "name": "sync-fixture",
                  "enabled": true
                }
              ]
            }
            """);

        var now = DateTime.UtcNow;
        _github.Items.Add(new GithubItem(
            301, IsPullRequest: false, "Integration test issue", "Fixture body",
            "open", [], now));
        _github.Comments[301] =
        [
            new GithubComment(9001, "tester", "@workflow-bot /plan", now, now),
        ];

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["EventLog:PollIntervalSeconds"] = "1",
            ["EventLog:VisibilityTimeoutSeconds"] = "30",
            ["EventLog:MaxAttempts"] = "3",
            ["EventLog:Batch"] = "10",
            ["Workers:Orchestrator:Enabled"] = "true",
            ["Workers:GithubSync:Enabled"] = "true",
            ["Orchestrator:PlanApprovalRequired"] = "false",
            ["Orchestrator:ManualAcceptanceRequired"] = "false",
            ["PI_AGENT_CONFIG_DIR"] = _configRoot,
        };

        _host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(settings))
            .ConfigureServices((context, services) =>
            {
                services.AddEventLog(context.Configuration);
                WorkflowTestServices.UseSharedEventLog(services, _fx);
                services.AddPiPersistence(context.Configuration);
                services.AddOrchestrator(context.Configuration);
                services.AddGithubSync(context.Configuration);
                services.RemoveAll<IGithubReadApi>();
                services.AddSingleton<IGithubReadApi>(_github);
            })
            .Build();

        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
            _host = null;
        }

        if (Directory.Exists(_configRoot))
            Directory.Delete(_configRoot, recursive: true);
    }

    [Fact]
    public async Task Synced_issue_command_flows_through_the_real_orchestrator_consumer()
    {
        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 1,
            "GithubSync and Orchestrator to produce one RunScheduled event",
            events => $"RunScheduled count: {events.Length}");

        var appended = await _fx.AppendedAsync();
        Assert.Contains(appended, e => e is ItemChanged
        {
            Owner: "workflow-tests",
            Repo: "sync-fixture",
            Number: 301,
        });
        Assert.Contains(appended, e => e is CommentChanged
        {
            Owner: "workflow-tests",
            Repo: "sync-fixture",
            ItemNumber: 301,
            CommentId: 9001,
        });

        var command = Assert.Single(appended.OfType<UserCommand>());
        Assert.Equal("plan", command.Command);
        Assert.Equal("tester", _github.LastPermissionLookupLogin);
        Assert.Equal("write", command.AuthorPermission);

        var run = Assert.Single(scheduled);
        Assert.Equal("workflow-tests", run.Input.Owner);
        Assert.Equal("sync-fixture", run.Input.Repo);
        Assert.Equal(301, run.Input.ItemNumber);
        Assert.Equal("planner", run.Input.Profile);

        var state = _host!.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var workflow = await state.FindWorkflowAsync(
            new ItemRef("workflow-tests", "sync-fixture", 301), uow, CancellationToken.None);
        Assert.NotNull(workflow);
        Assert.Equal(WorkflowStatuses.Active, workflow.Status);
        Assert.NotNull(await state.GetActiveTaskAsync(workflow.Id, uow, CancellationToken.None));
    }

    [Fact]
    public async Task Syncing_a_closed_issue_emits_item_closed_and_closes_the_existing_workflow()
    {
        const long itemNumber = 301;
        var state = _host!.Services.GetRequiredService<IOrchestrationState>();

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "GithubSync and Orchestrator to create the initial Workflow",
            events => $"RunScheduled count: {events.Length}");
        var run = Assert.Single(scheduled);
        var runId = run.RunId!.Value;

        var initial = await ReadStateAsync(state, runId);
        Assert.Equal(WorkflowStatuses.Active, initial.Workflow.Status);
        Assert.Equal(TaskStatuses.Queued, initial.Task.Status);
        Assert.Equal(RunStatuses.Scheduled, initial.Run.Status);

        var closedAt = DateTime.UtcNow.AddSeconds(5);
        _github.Items[0] = new GithubItem(
            itemNumber, IsPullRequest: false, "Integration test issue", "Fixture body",
            "closed", [], closedAt);

        var syncWorker = _host.Services.GetServices<IHostedService>()
            .OfType<GithubSyncWorker>()
            .Single();
        await syncWorker.SyncRepoAsync(
            new SyncConfig.RepoConfig("workflow-tests", "sync-fixture"),
            CancellationToken.None);

        var closed = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<ItemClosed>()
                .Where(e => e.Number == itemNumber).ToArray(),
            events => events.Length == 1,
            "GithubSync to emit the ItemClosed terminal event",
            events => $"ItemClosed count: {events.Length}");
        Assert.Equal("workflow-tests", Assert.Single(closed).Owner);
        Assert.Equal("sync-fixture", closed[0].Repo);

        var final = await EventuallyAsync(
            () => ReadStateAsync(state, runId),
            value => value.Workflow.Status == WorkflowStatuses.Closed
                && value.Task.Status == TaskStatuses.Cancelled,
            "Orchestrator to close the Workflow and cancel its queued Task",
            value => $"Workflow={value.Workflow.Status}, Task={value.Task.Status}, Run={value.Run.Status}");

        Assert.Equal(WorkflowStatuses.Closed, final.Workflow.Status);
        Assert.Equal(TaskStatuses.Cancelled, final.Task.Status);
        Assert.Equal(RunStatuses.Scheduled, final.Run.Status);
        Assert.Single(await _fx.AppendedAsync(),
            e => e is RunStopRequested stop && stop.RunId == runId);
    }

    [Fact]
    public async Task Ordinary_comments_and_bot_notifications_do_not_resume_a_parked_task()
    {
        const long itemNumber = 301;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "GithubSync and Orchestrator to produce the initial Run",
            events => $"RunScheduled count: {events.Length}");
        var run = Assert.Single(scheduled);

        await log.AppendAsync(new BlockerReported
        {
            Owner = "workflow-tests",
            Repo = "sync-fixture",
            ItemNumber = itemNumber,
            RunId = run.RunId,
            TaskId = run.TaskId,
            WorkflowId = run.WorkflowId,
            Description = "A human decision is required",
            Cause = "The agent cannot continue autonomously",
            Options = ["Continue", "Change scope"],
        }, CancellationToken.None);

        await EventuallyAsync(
            async () =>
            {
                await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
                return await state.GetTaskAsync(run.TaskId!.Value, uow, CancellationToken.None);
            },
            task => task.Status == TaskStatuses.WaitingForHuman,
            "Orchestrator to park the Task before checking new comments",
            task => $"Task status: {task.Status}");

        var originalComment = _github.Comments[itemNumber][0];
        _github.Comments[itemNumber] =
        [
            originalComment,
            new GithubComment(9002, "tester", "A regular discussion comment.", DateTime.UtcNow, DateTime.UtcNow),
            new GithubComment(9003, "workflow-bot", "@workflow-bot /resume", DateTime.UtcNow, DateTime.UtcNow),
        ];

        var syncWorker = _host.Services.GetServices<IHostedService>()
            .OfType<GithubSyncWorker>()
            .Single();
        await syncWorker.SyncRepoAsync(
            new SyncConfig.RepoConfig("workflow-tests", "sync-fixture"),
            CancellationToken.None);

        var appended = await _fx.AppendedAsync();
        Assert.Equal(3, appended.OfType<CommentChanged>()
            .Count(e => e.ItemNumber == itemNumber));

        Assert.Single(appended.OfType<UserCommand>(),
            command => command.ItemNumber == itemNumber);
        Assert.DoesNotContain(appended.OfType<UserCommand>(),
            command => command.ItemNumber == itemNumber && command.Command == "resume");
        Assert.Single(appended.OfType<RunScheduled>(),
            e => e.Input.ItemNumber == itemNumber);

        await using var finalUow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var finalTask = await state.GetTaskAsync(run.TaskId!.Value, finalUow, CancellationToken.None);
        Assert.Equal(TaskStatuses.WaitingForHuman, finalTask.Status);
    }

    private async Task<(WorkflowRow Workflow, TaskRow Task, RunRow Run)> ReadStateAsync(
        IOrchestrationState state, long runId)
    {
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var run = await state.GetRunAsync(runId, uow, CancellationToken.None);
        var task = await state.GetTaskAsync(run.TaskId, uow, CancellationToken.None);
        var workflow = await state.GetWorkflowAsync(task.WorkflowId, uow, CancellationToken.None);
        return (workflow, task, run);
    }

    private static async Task<T> EventuallyAsync<T>(
        Func<Task<T>> read,
        Func<T, bool> predicate,
        string description,
        Func<T, string> format)
    {
        var stopwatch = Stopwatch.StartNew();
        var last = default(T)!;

        do
        {
            last = await read();
            if (predicate(last))
                return last;

            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
        while (stopwatch.Elapsed < WaitTimeout);

        throw new TimeoutException(
            $"Timed out waiting for {description} after {WaitTimeout}. Last observation: {format(last)}");
    }

    private sealed class RecordingGithubReadApi : IGithubReadApi
    {
        public List<GithubItem> Items { get; } = [];
        public ConcurrentDictionary<long, IReadOnlyList<GithubComment>> Comments { get; } = new();
        public string? LastPermissionLookupLogin { get; private set; }

        public Task<IReadOnlyList<GithubItem>> ListItemsAsync(
            string owner, string repo, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GithubItem>>(Items);

        public Task<IReadOnlyList<GithubComment>> ListCommentsAsync(
            string owner, string repo, long itemNumber, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GithubComment>>(
                Comments.TryGetValue(itemNumber, out var comments) ? comments : []);

        public Task<string?> GetPullHeadShaAsync(
            string owner, string repo, long prNumber, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        public Task<IReadOnlyList<GithubReview>> ListReviewsAsync(
            string owner, string repo, long prNumber, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GithubReview>>([]);

        public Task<string?> GetPermissionAsync(
            string owner, string repo, string login, CancellationToken ct)
        {
            LastPermissionLookupLogin = login;
            return Task.FromResult<string?>("write");
        }
    }
}
