using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Platform.Config;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// The EventLog Settings group (ADR-0011): the delivery tuning (docs/eventlog.md
/// "Configuration knobs" — poll cadence, visibility timeout, max attempts, claim batch)
/// is explicit in the settings file, the DTO carries no defaults, and a missing or
/// invalid key fails host startup naming the key. The running consumers re-read the
/// file — the delivery behavior below flows from the fixture file, not from code.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowEventLogSettingsTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);
    private readonly PostgresFixture _fx;
    private readonly string _configRoot = Path.Combine(
        Path.GetTempPath(), "pi-agent-eventlog-settings-tests", Guid.NewGuid().ToString("N"));

    public WorkflowEventLogSettingsTests(PostgresFixture fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();
        Directory.CreateDirectory(_configRoot);
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_configRoot))
            Directory.Delete(_configRoot, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Missing_EventLog_key_fails_host_startup_naming_the_key()
    {
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "settings.json"), """
            {
              "EventLog": {
                "PollIntervalSeconds": 1,
                "VisibilityTimeoutSeconds": 2,
                "MaxAttempts": 2
              }
            }
            """);

        using var host = HostBuilder(_configRoot).Build();

        var failure = await Record.ExceptionAsync(() => host.StartAsync());

        Assert.IsType<ConfigException>(failure);
        Assert.Contains("EventLog:Batch", failure!.Message);
    }

    [Fact]
    public async Task Missing_EventLog_section_fails_host_startup_naming_the_key()
    {
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "settings.json"), "{}");

        using var host = HostBuilder(_configRoot).Build();

        var failure = await Record.ExceptionAsync(() => host.StartAsync());

        Assert.IsType<ConfigException>(failure);
        Assert.Contains("EventLog:", failure!.Message);
    }

    [Fact]
    public async Task Invalid_EventLog_key_fails_host_startup_naming_the_key()
    {
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "settings.json"), """
            {
              "EventLog": {
                "PollIntervalSeconds": 1,
                "VisibilityTimeoutSeconds": 2,
                "MaxAttempts": 0,
                "Batch": 10
              }
            }
            """);

        using var host = HostBuilder(_configRoot).Build();

        var failure = await Record.ExceptionAsync(() => host.StartAsync());

        Assert.IsType<ConfigException>(failure);
        Assert.Contains("EventLog:MaxAttempts", failure!.Message);
    }

    [Fact]
    public async Task MaxAttempts_flows_from_the_fixture_file_into_the_running_delivery()
    {
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "settings.json"), """
            {
              "EventLog": {
                "PollIntervalSeconds": 1,
                "VisibilityTimeoutSeconds": 2,
                "MaxAttempts": 2,
                "Batch": 10
              }
            }
            """);

        await _fx.Log.AppendAsync(
            new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 10, Author = "a", Body = "b", Deleted = false },
            CancellationToken.None);
        using var host = HostBuilder(_configRoot).Build();
        var consumer = Assert.IsType<AlwaysFailingConsumer>(host.Services.GetRequiredService<IEventConsumer>());

        await host.StartAsync();
        try
        {
            // two failed deliveries straight from the file's MaxAttempts=2, then dead-letter
            var deadLettered = await EventuallyAsync(
                async () => (consumer.Attempts.ToArray(), await _fx.Log.ListDeadLettersAsync(10, CancellationToken.None)),
                state => state is ({ Length: 2 }, { Count: 1 }) dead && dead.Item2[0].Attempts == 2,
                "the file's MaxAttempts=2 to dead-letter the event after two failed deliveries",
                state => $"attempts: [{string.Join(", ", state.Item1)}], dead letters: {state.Item2.Count}");
            Assert.Equal(2, deadLettered.Item2[0].Attempts);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Rewriting_the_settings_file_mid_run_applies_from_the_next_cycle_on()
    {
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "settings.json"), """
            {
              "EventLog": {
                "PollIntervalSeconds": 1,
                "VisibilityTimeoutSeconds": 2,
                "MaxAttempts": 100,
                "Batch": 10
              }
            }
            """);

        using var host = HostBuilder(_configRoot).Build();
        var consumer = Assert.IsType<AlwaysFailingConsumer>(host.Services.GetRequiredService<IEventConsumer>());

        await host.StartAsync();
        try
        {
            await _fx.Log.AppendAsync(
                new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 11, Author = "a", Body = "b", Deleted = false },
                CancellationToken.None);

            _ = await EventuallyAsync(
                async () => consumer.Attempts.ToArray(),
                attempts => attempts.Length >= 1,
                "the first failed delivery under the file's MaxAttempts=100",
                attempts => $"attempts: [{string.Join(", ", attempts)}]");

            // the operator lowers MaxAttempts in the running file — no restart
            await File.WriteAllTextAsync(Path.Combine(_configRoot, "settings.json"), """
                {
                  "EventLog": {
                    "PollIntervalSeconds": 1,
                    "VisibilityTimeoutSeconds": 2,
                    "MaxAttempts": 2,
                    "Batch": 10
                  }
                }
                """);

            // dead-lettering is impossible under the file's original MaxAttempts=100 —
            // a parked event proves the rewritten MaxAttempts=2 was read without a restart
            // (attempts may keep growing while the file watcher lands, so only the
            // dead-letter's existence pins the behavior)
            var deadLettered = await EventuallyAsync(
                async () => (consumer.Attempts.ToArray(), await _fx.Log.ListDeadLettersAsync(10, CancellationToken.None)),
                state => state is ({ Length: >= 2 }, { Count: 1 }),
                "the rewritten MaxAttempts=2 to dead-letter the event on the next failed delivery",
                state => $"attempts: [{string.Join(", ", state.Item1)}], dead letters: {state.Item2.Count}");
            Assert.Single(deadLettered.Item2);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private IHostBuilder HostBuilder(string configRoot) =>
        Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureAppConfiguration((_, configuration) =>
                configuration.AddSettingsFile(configRoot).AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
                }))
            .ConfigureServices((context, services) =>
            {
                services.AddEventLog(context.Configuration);
                WorkflowTestServices.UseSharedEventLog(services, _fx);
                // a consumer runner is the EventLog group's reader: without it nothing
                // reads the settings and a missing key would fail nobody
                services.AddSingleton<IEventConsumer>(new AlwaysFailingConsumer());
                services.AddHostedService<EventConsumerRunner<IEventConsumer>>();
            });

    private static async Task<T> EventuallyAsync<T>(
        Func<Task<T>> read,
        Func<T, bool> predicate,
        string expectation,
        Func<T, string> describe,
        TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? WaitTimeout);
        while (DateTime.UtcNow < deadline)
        {
            var state = await read();
            if (predicate(state))
                return state;
            await Task.Delay(100);
        }

        Assert.Fail($"waited for {expectation}, last state: {describe(await read())}");
        return default!;
    }

    private sealed class AlwaysFailingConsumer : EventConsumer<CommentChanged>
    {
        public List<int> Attempts { get; } = [];

        protected override Task HandleAsync(CommentChanged evt, int attempt, long causationId, CancellationToken ct)
        {
            Attempts.Add(attempt);
            throw new InvalidOperationException("always fails");
        }
    }
}
