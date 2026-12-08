using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Events.Postgres;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// Exercises the production EventConsumerRunner and PostgreSQL queue together.
/// Only the consumer's business handler is deterministic test code.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowEventDeliveryPipelineTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);
    private readonly PostgresFixture _fx;

    public WorkflowEventDeliveryPipelineTests(PostgresFixture fx) => _fx = fx;

    public async Task InitializeAsync() => await _fx.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Hosted_consumer_redelivers_a_transient_failure_and_acknowledges_the_retry()
    {
        const long commentId = 88001;
        var consumer = new ProbeConsumer(failFirstAttempt: true, alwaysFail: false);
        using var host = CreateHost(consumer, maxAttempts: 3);
        await _fx.Log.AppendAsync(Comment(commentId), CancellationToken.None);

        await host.StartAsync();
        try
        {
            await EventuallyAsync(
                async () => await ReadAttemptsAsync(consumer),
                attempts => attempts.SequenceEqual([1, 2]),
                "hosted consumer to fail once and succeed on redelivery",
                attempts => $"attempts: [{string.Join(", ", attempts)}]");

            await EventuallyAsync(
                () => _fx.PendingCountAsync(),
                count => count == 0,
                "EventLog to acknowledge the successfully retried event",
                count => $"pending events: {count}");

            Assert.Empty(await _fx.Log.ListDeadLettersAsync(10, CancellationToken.None));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Hosted_consumer_moves_an_exhausted_event_to_dead_letter_and_replay_resets_attempt()
    {
        const long commentId = 88002;
        var consumer = new ProbeConsumer(failFirstAttempt: false, alwaysFail: true);
        using var host = CreateHost(consumer, maxAttempts: 2);
        await _fx.Log.AppendAsync(Comment(commentId), CancellationToken.None);

        await host.StartAsync();
        IReadOnlyList<DeadLetterEntry> dead;
        try
        {
            dead = await EventuallyAsync(
                () => _fx.Log.ListDeadLettersAsync(10, CancellationToken.None),
                entries => entries.Count == 1,
                "hosted consumer to exhaust retries and dead-letter the event",
                entries => $"dead-letter entries: {entries.Count}");

            Assert.Equal(2, dead[0].Attempts);
            Assert.Equal(nameof(CommentChanged), dead[0].Type);
            var attempts = await ReadAttemptsAsync(consumer);
            Assert.Equal(new[] { 1, 2 }, attempts);
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.True(await _fx.Log.ReplayDeadLetterAsync(dead[0].Id, CancellationToken.None));
        var replayed = Assert.Single(await _fx.Log.ClaimAsync(
            [nameof(CommentChanged)], 10, TimeSpan.FromSeconds(30), CancellationToken.None));
        Assert.Equal(1, replayed.Attempt);
        Assert.Equal(commentId, Assert.IsType<CommentChanged>(replayed.Event).CommentId);
        await _fx.Log.AckAsync(replayed.Id, CancellationToken.None);
        Assert.Empty(await _fx.Log.ListDeadLettersAsync(10, CancellationToken.None));
        Assert.Equal(0, await _fx.PendingCountAsync());
    }

    [Fact]
    public async Task Hosted_consumer_restart_recovers_an_event_left_claimed_by_the_stopped_worker()
    {
        const long commentId = 88003;
        var interrupted = new InterruptibleConsumer();
        using var firstHost = CreateHost(interrupted, maxAttempts: 3, visibilityTimeoutSeconds: 1);
        await _fx.Log.AppendAsync(Comment(commentId), CancellationToken.None);

        await firstHost.StartAsync();
        await interrupted.Started.Task.WaitAsync(WaitTimeout);
        await firstHost.StopAsync();

        var recovered = new ProbeConsumer(failFirstAttempt: false, alwaysFail: false);
        using var restartedHost = CreateHost(recovered, maxAttempts: 3, visibilityTimeoutSeconds: 1);
        await restartedHost.StartAsync();
        try
        {
            await EventuallyAsync(
                async () => await ReadAttemptsAsync(recovered),
                attempts => attempts.SequenceEqual([2]),
                "restarted consumer to recover the expired claim",
                attempts => $"attempts: [{string.Join(", ", attempts)}]");

            await EventuallyAsync(
                () => _fx.PendingCountAsync(),
                count => count == 0,
                "restarted consumer to acknowledge the recovered event",
                count => $"pending events: {count}");
        }
        finally
        {
            await restartedHost.StopAsync();
        }

        Assert.Empty(await _fx.Log.ListDeadLettersAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Hosted_consumers_preserve_stream_order_without_blocking_independent_streams()
    {
        const long firstItem = 88101;
        const long independentItem = 88102;
        var consumer = new StreamOrderingConsumer();
        using var firstHost = CreateHost(consumer, maxAttempts: 3, batch: 1);
        using var secondHost = CreateHost(consumer, maxAttempts: 3, batch: 1);

        await _fx.Log.AppendAsync(Comment(firstItem, 88111), CancellationToken.None);
        await _fx.Log.AppendAsync(Comment(firstItem, 88112), CancellationToken.None);
        await _fx.Log.AppendAsync(Comment(independentItem, 88113), CancellationToken.None);

        await Task.WhenAll(firstHost.StartAsync(), secondHost.StartAsync());
        await consumer.FirstStarted.Task.WaitAsync(WaitTimeout);

        try
        {
            await EventuallyAsync(
                () => Task.FromResult(consumer.Processed.ToArray()),
                events => events.Contains(88113),
                "second consumer to process an independent stream while the first stream is blocked",
                events => $"processed comment ids: [{string.Join(", ", events)}]");

            Assert.DoesNotContain(88112, consumer.Processed);
            Assert.True(consumer.FirstStarted.Task.IsCompleted);

            consumer.ReleaseFirst.TrySetResult();

            await EventuallyAsync(
                () => Task.FromResult(consumer.Processed.ToArray()),
                events => events.Length == 3,
                "both consumers to finish the ordered stream and independent event",
                events => $"processed comment ids: [{string.Join(", ", events)}]");

            var processed = consumer.Processed.ToArray();
            Assert.Equal(3, processed.Length);
            Assert.True(Array.IndexOf(processed, 88111) < Array.IndexOf(processed, 88112));
        }
        finally
        {
            consumer.ReleaseFirst.TrySetResult();
            await Task.WhenAll(firstHost.StopAsync(), secondHost.StopAsync());
        }

        Assert.Equal(0, await _fx.PendingCountAsync());
    }

    private IHost CreateHost(IEventConsumer consumer, int maxAttempts, int visibilityTimeoutSeconds = 30, int batch = 10) =>
        Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddSingleton<IEventQueue>(_fx.Log);
                services.AddSingleton<IOptionsMonitor<EventLogOptions>>(new FixedOptionsMonitor(new EventLogOptions
                {
                    PollIntervalSeconds = 1,
                    VisibilityTimeoutSeconds = visibilityTimeoutSeconds,
                    MaxAttempts = maxAttempts,
                    Batch = batch,
                }));
                services.AddSingleton<IEventConsumer>(consumer);
                services.AddHostedService<EventConsumerRunner<IEventConsumer>>();
            })
            .Build();

    private static CommentChanged Comment(long itemNumber, long commentId) => new()
    {
        Owner = "workflow-tests",
        Repo = "event-delivery",
        ItemNumber = itemNumber,
        CommentId = commentId,
        Author = "tester",
        Body = "delivery test",
        Deleted = false,
    };

    private static CommentChanged Comment(long commentId) => new()
    {
        Owner = "workflow-tests",
        Repo = "event-delivery",
        ItemNumber = commentId,
        CommentId = commentId,
        Author = "tester",
        Body = "delivery test",
        Deleted = false,
    };

    private static Task<int[]> ReadAttemptsAsync(ProbeConsumer consumer) =>
        Task.FromResult(consumer.Attempts.ToArray());

    private sealed class FixedOptionsMonitor(EventLogOptions options) : IOptionsMonitor<EventLogOptions>
    {
        public EventLogOptions CurrentValue => options;
        public EventLogOptions Get(string? name) => options;
        public IDisposable? OnChange(Action<EventLogOptions, string?> listener) => null;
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

    private sealed class StreamOrderingConsumer : EventConsumer<CommentChanged>
    {
        public TaskCompletionSource FirstStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<long> Processed { get; } = new();

        protected override async Task HandleAsync(
            CommentChanged evt, int attempt, long causationId, CancellationToken ct)
        {
            if (evt.CommentId == 88111)
            {
                FirstStarted.TrySetResult();
                await ReleaseFirst.Task.WaitAsync(ct);
            }

            Processed.Enqueue(evt.CommentId);
        }
    }

    private sealed class InterruptibleConsumer : EventConsumer<CommentChanged>
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task HandleAsync(
            CommentChanged evt, int attempt, long causationId, CancellationToken ct)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    private sealed class ProbeConsumer(bool failFirstAttempt, bool alwaysFail)
        : EventConsumer<CommentChanged>
    {
        public ConcurrentQueue<int> Attempts { get; } = new();

        protected override Task HandleAsync(
            CommentChanged evt, int attempt, long causationId, CancellationToken ct)
        {
            Attempts.Enqueue(attempt);
            if (alwaysFail || (failFirstAttempt && attempt == 1))
                throw new InvalidOperationException("deterministic delivery failure");
            return Task.CompletedTask;
        }
    }
}
