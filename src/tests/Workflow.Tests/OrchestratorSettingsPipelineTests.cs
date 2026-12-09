using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Orchestration;
using PiAgent.Orchestration.State;
using PiAgent.Persistence;
using PiAgent.Platform.Config;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// The Orchestrator Settings group (ADR-0011, ticket #118): the reactor's policies — min
/// command permission, worker profile, run retries, default-branch fallback, the Status
/// label vocabulary, the awaiting-user label, profile secret names, resume-session flags —
/// read from the fixture settings.json; the DTO carries no defaults. The freeze into
/// run_scheduled (profile secret NAMES, resume-session) keeps its behavior; only the
/// source moves (the old system.json is gone).
/// </summary>
[Collection("PostgresLog")]
public sealed class OrchestratorSettingsPipelineTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

    // the fixture deliberately uses a profile name and vocabulary the code never hardcodes:
    // only the settings file can produce these values (the "unchanged behavior" pin)
    private const string FixtureSettings = """
        {
          "Orchestrator": {
            "MinCommandPermission": "write",
            "WorkerProfile": "fixture-worker",
            "MaxRunRetries": 2,
            "DefaultBranchFallback": "trunk",
            "ProfileSecrets": { "fixture-worker": ["github-write-pat.txt", "auth.json"], "stub": [] },
            "StatusLabels": ["building", "verifying", "delivered"],
            "AwaitingUserLabel": "handoff",
            "ProfileResumeSession": { "fixture-worker": true }
          }
        }
        """;

    private readonly PostgresFixture _fx;
    private readonly string _configRoot = Path.Combine(
        Path.GetTempPath(), "pi-agent-orchestrator-settings-tests", Guid.NewGuid().ToString("N"));
    private IHost? _host;

    public OrchestratorSettingsPipelineTests(PostgresFixture fx)
    {
        _fx = fx;
    }

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();
    }

    public Task DisposeAsync()
    {
        _host?.StopAsync().GetAwaiter().GetResult();
        _host?.Dispose();
        _host = null;

        if (Directory.Exists(_configRoot))
            Directory.Delete(_configRoot, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Scheduled_run_carries_the_settings_values_and_frozen_profile_secrets()
    {
        StartHost(FixtureSettings);
        const long itemNumber = 401;
        var log = _host!.Services.GetRequiredService<IEventLog>();

        await log.AppendAsync(Command(itemNumber), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 1,
            "one RunScheduled event",
            events => $"RunScheduled count: {events.Length}");

        var run = Assert.Single(scheduled);
        // the freeze is unchanged (ADR-0011): the secret NAMES travel in run_scheduled —
        // only their source moved (settings.json `Orchestrator:ProfileSecrets`)
        Assert.Equal("fixture-worker", run.Input.Profile);
        Assert.Equal("trunk", run.Input.DefaultBranch); // fallback: no registry entry
        Assert.Equal(["github-write-pat.txt", "auth.json"], run.Secrets);
    }

    [Fact]
    public async Task The_status_label_vocabulary_comes_from_the_settings_file()
    {
        StartHost(FixtureSettings);
        const long itemNumber = 402;
        var log = _host!.Services.GetRequiredService<IEventLog>();

        await log.AppendAsync(Command(itemNumber), CancellationToken.None);
        var first = (await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 1,
            "one RunScheduled event",
            events => $"RunScheduled count: {events.Length}")).Single();

        // the run claims itself, then reports a status from the fixture vocabulary
        await log.AppendAsync(new RunProcessing
        {
            RunId = first.RunId, WorkflowId = first.WorkflowId,
            Owner = "workflow-tests", Repo = "fixture", ItemNumber = itemNumber,
        }, CancellationToken.None);
        await log.AppendAsync(new ProgressReported
        {
            Owner = "workflow-tests", Repo = "fixture", ItemNumber = itemNumber,
            RunId = 1, Status = "building",
        }, CancellationToken.None);

        var labels = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishLabel>().ToArray(),
            labels => labels.Any(l => l.Remove == false && l.Label == "building"),
            "the fixture vocabulary's status label to be published",
            labels => $"published labels: [{string.Join(", ", labels.Select(l => $"{(l.Remove ? "-" : "+")}{l.Label}"))}]");
        // the other vocabulary labels are removed so the issue shows one current status
        Assert.Contains(labels, l => l.Remove && l.Label == "verifying");
        Assert.Contains(labels, l => l.Remove && l.Label == "delivered");
    }

    [Fact]
    public async Task Park_and_resume_follow_the_settings_file_labels_and_resume_flag()
    {
        StartHost(FixtureSettings);
        const long itemNumber = 403;
        var log = _host!.Services.GetRequiredService<IEventLog>();

        await log.AppendAsync(Command(itemNumber), CancellationToken.None);
        var first = (await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 1,
            "one RunScheduled event",
            events => $"RunScheduled count: {events.Length}")).Single();

        // the run claims itself, escalates, parks — the awaiting-user overlay is the
        // fixture's label, not the code's former default
        await log.AppendAsync(new RunProcessing
        {
            RunId = first.RunId!.Value, WorkflowId = first.WorkflowId,
            Owner = "workflow-tests", Repo = "fixture", ItemNumber = itemNumber,
        }, CancellationToken.None);
        await log.AppendAsync(new BlockerReported
        {
            Owner = "workflow-tests", Repo = "fixture", ItemNumber = itemNumber,
            RunId = first.RunId.Value, CommentUrl = "https://github.com/workflow-tests/fixture/issues/403#issuecomment-9",
        }, CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishLabel>().ToArray(),
            labels => labels.Any(l => l.Remove == false && l.Label == "handoff"),
            "the parked Workflow to apply the fixture's awaiting-user label",
            labels => $"published labels: [{string.Join(", ", labels.Select(l => $"{(l.Remove ? "-" : "+")}{l.Label}"))}]");

        // the Run Worker's response to the stop request: the parked Run settles cancelled
        await log.AppendAsync(new RunCancelled
        {
            RunId = first.RunId.Value, Owner = "workflow-tests", Repo = "fixture", ItemNumber = itemNumber,
        }, CancellationToken.None);

        // /resume: the fixture's resume flag continues the previous Run's pi session
        await log.AppendAsync(Command(itemNumber, command: "/resume", commentId: 902, text: "the answer"), CancellationToken.None);

        var resumed = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 2,
            "the resumed RunScheduled event",
            events => $"RunScheduled count: {events.Length}");
        var second = resumed.Last();
        Assert.NotEqual(first.RunId, second.RunId);
        Assert.Equal(first.Input.SessionId, second.Input.SessionId); // the session continues
        Assert.Equal(first.RunId, second.Input.ResumeRunId);
        Assert.Equal("the answer", second.Input.Command); // the reply text is in the input
    }

    [Fact]
    public async Task The_min_command_permission_comes_from_the_settings_file()
    {
        // maintain required: a write author is rejected — only the settings file can demand it
        StartHost(FixtureSettings.Replace("\"MinCommandPermission\": \"write\"", "\"MinCommandPermission\": \"maintain\""));
        const long itemNumber = 404;
        var log = _host!.Services.GetRequiredService<IEventLog>();

        await log.AppendAsync(Command(itemNumber), CancellationToken.None);

        var comments = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishComment>().ToArray(),
            comments => comments.Any(c => c.Body.Contains("lacks the required permission (maintain)")),
            "the command to be rejected naming the fixture's permission tier",
            comments => $"published comments: [{string.Join(" | ", comments.Select(c => c.Body))}]");
        Assert.DoesNotContain(await _fx.AppendedAsync(), e => e is RunScheduled);
    }

    [Fact]
    public async Task Missing_settings_key_fails_naming_the_key()
    {
        StartHost(FixtureSettings.Replace("\"MinCommandPermission\": \"write\",\n    ", ""));
        var failure = await Record.ExceptionAsync(() =>
        {
            _ = _host!.Services.GetRequiredService<IOptions<OrchestrationOptions>>().Value;
            return Task.CompletedTask;
        });

        Assert.IsType<ConfigException>(failure);
        Assert.Contains("Orchestrator:MinCommandPermission", failure!.Message);
    }

    [Fact]
    public async Task An_invalid_profile_secret_name_fails_naming_the_key()
    {
        StartHost(FixtureSettings.Replace(
            "\"fixture-worker\": [\"github-write-pat.txt\", \"auth.json\"]",
            "\"fixture-worker\": [\"../escape\"]"));
        var failure = await Record.ExceptionAsync(() =>
        {
            _ = _host!.Services.GetRequiredService<IOptions<OrchestrationOptions>>().Value;
            return Task.CompletedTask;
        });

        Assert.IsType<ConfigException>(failure);
        Assert.Contains("Orchestrator:ProfileSecrets", failure!.Message);
        Assert.Contains("../escape", failure.Message);
    }

    private void StartHost(string settingsJson)
    {
        Directory.CreateDirectory(_configRoot);
        File.WriteAllText(Path.Combine(_configRoot, "settings.json"), settingsJson);

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["EventLog:PollIntervalSeconds"] = "1",
            ["EventLog:VisibilityTimeoutSeconds"] = "30",
            ["EventLog:MaxAttempts"] = "3",
            ["EventLog:Batch"] = "10",
            ["Workers:Orchestrator:Enabled"] = "true",
            ["Workers:Publisher:Enabled"] = "false",
            ["Workers:GithubSync:Enabled"] = "false",
            ["Workers:RunWorker:Enabled"] = "false",
        };

        _host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureAppConfiguration((_, configuration) =>
                configuration.AddSettingsFile(_configRoot).AddInMemoryCollection(settings))
            .ConfigureServices((context, services) =>
            {
                services.AddEventLog(context.Configuration);
                WorkflowTestServices.UseSharedEventLog(services, _fx);
                services.AddPiPersistence(context.Configuration);
                services.AddOrchestrator(context.Configuration);
            })
            .Build();
        _host.StartAsync().GetAwaiter().GetResult();
    }

    private static UserCommand Command(long itemNumber, string command = "/start", long? commentId = null, string? text = null) => new()
    {
        Owner = "workflow-tests",
        Repo = "fixture",
        ItemNumber = itemNumber,
        Command = command,
        CommentId = commentId ?? itemNumber * 10,
        Author = "tester",
        AuthorPermission = "write",
        Text = text ?? command,
    };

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

            // This is bounded state polling, not a timing assumption: the test proceeds
            // only after the observable database condition is satisfied.
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
        while (stopwatch.Elapsed < WaitTimeout);

        throw new TimeoutException($"{description} not observed within {WaitTimeout.TotalSeconds:s}s; last: {format(last)}");
    }
}
