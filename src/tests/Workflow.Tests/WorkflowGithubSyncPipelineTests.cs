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
using PiAgent.Platform.Config;
using PiAgent.Persistence.Entities;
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
        await _fx.ResetAsync();

        Directory.CreateDirectory(_configRoot);
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "settings.json"), """
            {
              "EventLog": {
                "PollIntervalSeconds": 1,
                "VisibilityTimeoutSeconds": 30,
                "MaxAttempts": 3,
                "Batch": 10
              },
              "GithubSync": {
                "PollIntervalSeconds": 1,
                "BotLogin": "workflow-bot",
                "PageSize": 100,
              },
              "Orchestrator": {
                "MinCommandPermission": "write",
                "WorkerProfile": "azh-worker",
                "MaxRunRetries": 2,
                "DefaultBranchFallback": "main",
                "ProfileSecrets": { "azh-worker": ["github-write-pat.txt", "auth.json"], "stub": [] },
                "StatusLabels": ["grilling", "writing-spec", "implementing", "verifying", "delivered"],
                "AwaitingUserLabel": "awaiting-user",
                "ProfileResumeSession": { "azh-worker": true }
              },
            }
            """);
        // the registered repository comes from the repository registry in Postgres (ADR-0011),
        // seeded through the fixture's DbContext — not from a config-plane file
        await using (var context = await _fx.ContextFactory.CreateDbContextAsync())
        {
            context.Repositories.Add(new RepositoryEntity
            {
                Owner = "workflow-tests",
                Name = "sync-fixture",
                Enabled = true,
                DefaultBranch = "main",
            });
            await context.SaveChangesAsync();
        }

        var now = DateTime.UtcNow;
        _github.Items.Add(new GithubItem(
            301, IsPullRequest: false, "Integration test issue", "Fixture body",
            "open", [], now));
        _github.Comments[301] =
        [
            new GithubComment(9001, "tester", "@workflow-bot /start", now, now),
        ];

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["Workers:Orchestrator:Enabled"] = "true",
            ["Workers:GithubSync:Enabled"] = "true",
            ["Workers:Publisher:Enabled"] = "false",
            ["Workers:RunWorker:Enabled"] = "false",
            ["PI_AGENT_CONFIG_DIR"] = _configRoot,
        };

        _host = SyncHostBuilder(_configRoot, settings).Build();

        await _host.StartAsync();
    }

    private IHostBuilder SyncHostBuilder(string configRoot, IReadOnlyDictionary<string, string?> settings) =>
        Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureAppConfiguration((_, configuration) =>
                configuration.AddSettingsFile(configRoot).AddInMemoryCollection(settings))
            .ConfigureServices((context, services) =>
            {
                services.AddEventLog(context.Configuration);
                WorkflowTestServices.UseSharedEventLog(services, _fx);
                services.AddPiPersistence(context.Configuration);
                services.AddOrchestrator(context.Configuration);
                services.AddGithubSync(context.Configuration);
                services.RemoveAll<IGithubReadApi>();
                services.AddSingleton<IGithubReadApi>(_github);
            });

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
    public async Task Missing_settings_key_fails_host_startup_naming_the_key()
    {
        var configRoot = Path.Combine(_configRoot, "missing-bot-login");
        Directory.CreateDirectory(configRoot);
        await File.WriteAllTextAsync(Path.Combine(configRoot, "settings.json"), """
            {
              "EventLog": {
                "PollIntervalSeconds": 1,
                "VisibilityTimeoutSeconds": 30,
                "MaxAttempts": 3,
                "Batch": 10
              },
              "GithubSync": {
                "PollIntervalSeconds": 60
              },
              "Orchestrator": {
                "MinCommandPermission": "write",
                "WorkerProfile": "azh-worker",
                "MaxRunRetries": 2,
                "DefaultBranchFallback": "main",
                "ProfileSecrets": { "azh-worker": ["github-write-pat.txt", "auth.json"], "stub": [] },
                "StatusLabels": ["grilling", "writing-spec", "implementing", "verifying", "delivered"],
                "AwaitingUserLabel": "awaiting-user",
                "ProfileResumeSession": { "azh-worker": true }
              },
            }
            """);

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["Workers:GithubSync:Enabled"] = "true",
            ["Workers:Orchestrator:Enabled"] = "false",
            ["Workers:Publisher:Enabled"] = "false",
            ["Workers:RunWorker:Enabled"] = "false",
            ["PI_AGENT_CONFIG_DIR"] = configRoot,
        };
        using var host = SyncHostBuilder(configRoot, settings).Build();

        var failure = await Record.ExceptionAsync(() => host.StartAsync());

        Assert.IsType<ConfigException>(failure);
        Assert.Contains("GithubSync:BotLogin", failure!.Message);
    }

    [Fact]
    public async Task Invalid_settings_key_fails_host_startup_naming_the_key()
    {
        var configRoot = Path.Combine(_configRoot, "invalid-cadence");
        Directory.CreateDirectory(configRoot);
        await File.WriteAllTextAsync(Path.Combine(configRoot, "settings.json"), """
            {
              "EventLog": {
                "PollIntervalSeconds": 1,
                "VisibilityTimeoutSeconds": 30,
                "MaxAttempts": 3,
                "Batch": 10
              },
              "GithubSync": {
                "PollIntervalSeconds": 0,
                "BotLogin": "workflow-bot",
                "PageSize": 100,
              },
              "Orchestrator": {
                "MinCommandPermission": "write",
                "WorkerProfile": "azh-worker",
                "MaxRunRetries": 2,
                "DefaultBranchFallback": "main",
                "ProfileSecrets": { "azh-worker": ["github-write-pat.txt", "auth.json"], "stub": [] },
                "StatusLabels": ["grilling", "writing-spec", "implementing", "verifying", "delivered"],
                "AwaitingUserLabel": "awaiting-user",
                "ProfileResumeSession": { "azh-worker": true }
              },
            }
            """);

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["Workers:GithubSync:Enabled"] = "true",
            ["Workers:Orchestrator:Enabled"] = "false",
            ["Workers:Publisher:Enabled"] = "false",
            ["Workers:RunWorker:Enabled"] = "false",
            ["PI_AGENT_CONFIG_DIR"] = configRoot,
        };
        using var host = SyncHostBuilder(configRoot, settings).Build();

        var failure = await Record.ExceptionAsync(() => host.StartAsync());

        Assert.IsType<ConfigException>(failure);
        Assert.Contains("GithubSync:PollIntervalSeconds", failure!.Message);
    }

    [Fact]
    public async Task Rewriting_the_settings_file_mid_run_applies_on_the_next_sync_cycle()
    {
        // cycle 1 ran under the committed fixture settings — the fixture command proves it:
        // only the old bot login (workflow-bot) derives a command from "@workflow-bot /start"
        var firstCycle = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<UserCommand>().ToArray(),
            commands => commands.Length == 1,
            "the first sync cycle to derive the fixture command",
            commands => $"UserCommand count: {commands.Length}");
        Assert.Equal("start", firstCycle[0].Command);

        await File.WriteAllTextAsync(Path.Combine(_configRoot, "settings.json"), """
            {
              "EventLog": {
                "PollIntervalSeconds": 1,
                "VisibilityTimeoutSeconds": 30,
                "MaxAttempts": 3,
                "Batch": 10
              },
              "GithubSync": {
                "PollIntervalSeconds": 1,
                "BotLogin": "workflow-bot-2",
                "PageSize": 100,
              },
              "Orchestrator": {
                "MinCommandPermission": "write",
                "WorkerProfile": "azh-worker",
                "MaxRunRetries": 2,
                "DefaultBranchFallback": "main",
                "ProfileSecrets": { "azh-worker": ["github-write-pat.txt", "auth.json"], "stub": [] },
                "StatusLabels": ["grilling", "writing-spec", "implementing", "verifying", "delivered"],
                "AwaitingUserLabel": "awaiting-user",
                "ProfileResumeSession": { "azh-worker": true }
              },
            }
            """);
        _github.Comments[301] =
        [
            new GithubComment(9002, "tester", "@workflow-bot-2 /start", DateTime.UtcNow, DateTime.UtcNow),
        ];

        // the mention only parses as a command under the NEW bot login — a UserCommand from
        // comment 9002 proves the running worker re-read the settings file without a restart
        var reloaded = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<UserCommand>()
                .Where(c => c.CommentId == 9002).ToArray(),
            commands => commands.Length == 1,
            "the next sync cycle to derive the command under the reloaded bot login",
            commands => $"UserCommand count for comment 9002: {commands.Length}");
        Assert.Equal("start", Assert.Single(reloaded).Command);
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
        Assert.Equal("start", command.Command);
        Assert.Equal("tester", _github.LastPermissionLookupLogin);
        Assert.Equal("write", command.AuthorPermission);

        var run = Assert.Single(scheduled);
        Assert.Equal("workflow-tests", run.Input.Owner);
        Assert.Equal("sync-fixture", run.Input.Repo);
        Assert.Equal(301, run.Input.ItemNumber);
        Assert.Equal("azh-worker", run.Input.Profile);
        Assert.Equal("main", run.Input.DefaultBranch); // the registry row's PR base branch

        var state = _host!.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var workflow = await state.FindWorkflowAsync(
            new ItemRef("workflow-tests", "sync-fixture", 301), uow, CancellationToken.None);
        Assert.NotNull(workflow);
        Assert.Equal(WorkflowStatuses.Working, workflow.Status);
        Assert.NotNull(await state.GetActiveRunAsync(workflow.Id, uow, CancellationToken.None));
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
        var runId = Assert.Single(scheduled).RunId!.Value;

        await using var read = await state.Factory.BeginAsync(null, CancellationToken.None);
        var initial = await state.GetWorkflowAsync(
            (await state.GetRunAsync(runId, read, CancellationToken.None)).WorkflowId, read, CancellationToken.None);
        Assert.Equal(WorkflowStatuses.Working, initial.Status);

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

        var finalWorkflow = await EventuallyAsync(
            async () => await ReadWorkflowAsync(state, initial.Id),
            workflow => workflow.Status == WorkflowStatuses.Closed,
            "Orchestrator to close the Workflow",
            workflow => $"Workflow={workflow.Status}");

        Assert.Equal(WorkflowStatuses.Closed, finalWorkflow.Status);
        // the queued run (never claimed in this loop) settles by the Orchestrator's
        // cancel-pending path, not a stop request (ADR-0010 amendment #106)
        Assert.DoesNotContain(await _fx.AppendedAsync(), e => e is RunStopRequested);
        await using (var uow = await state.Factory.BeginAsync(null, CancellationToken.None))
            Assert.Equal("cancelled", (await state.GetRunAsync(runId, uow, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Ordinary_comments_and_bot_notifications_do_not_resume_a_parked_workflow()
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
            WorkflowId = run.WorkflowId,
        }, CancellationToken.None);

        await EventuallyAsync(
            async () => await ReadWorkflowAsync(state, run.WorkflowId!.Value),
            workflow => workflow.Status == WorkflowStatuses.WaitingForHuman,
            "Orchestrator to park the Workflow before checking new comments",
            workflow => $"Workflow status: {workflow.Status}");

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
        var finalWorkflow = await state.GetWorkflowAsync(run.WorkflowId!.Value, finalUow, CancellationToken.None);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, finalWorkflow.Status);
    }

    [Fact]
    public async Task A_disabled_registry_row_is_not_registered_for_the_sync()
    {
        // a second row, disabled in the registry (ADR-0011): the sync polls enabled rows only.
        // The host is not started — resolving the sync config IS the registry read.
        await using (var context = await _fx.ContextFactory.CreateDbContextAsync())
        {
            context.Repositories.Add(new RepositoryEntity
            {
                Owner = "workflow-tests",
                Name = "disabled-fixture",
                Enabled = false,
            });
            await context.SaveChangesAsync();
        }

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["Workers:Orchestrator:Enabled"] = "false",
            ["Workers:Publisher:Enabled"] = "false",
            ["Workers:GithubSync:Enabled"] = "false",
            ["Workers:RunWorker:Enabled"] = "false",
            ["PI_AGENT_CONFIG_DIR"] = _configRoot,
        };

        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(settings))
            .ConfigureServices((context, services) => services.AddGithubSync(context.Configuration))
            .Build();

        var config = host.Services.GetRequiredService<SyncConfig>();
        var repo = Assert.Single(config.Repositories);
        Assert.Equal("workflow-tests", repo.Owner);
        Assert.Equal("sync-fixture", repo.Name);
    }

    private async Task<WorkflowRow> ReadWorkflowAsync(IOrchestrationState state, Guid workflowId)
    {
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        return await state.GetWorkflowAsync(workflowId, uow, CancellationToken.None);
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
