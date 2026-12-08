using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Events.Postgres;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Events.Tests;

/// <summary>
/// Delivery semantics of the EventLog contract (docs/eventlog.md invariants) through the
/// real Postgres adapter: at-least-once, per-stream head-of-line, dead-letter, replay,
/// transactional append.
/// </summary>
[Collection("PostgresLog")]
public sealed class DeliverySemanticsTests : IAsyncLifetime
{
    private readonly PostgresFixture _fx;
    private readonly EventQueueStore _store;

    public DeliverySemanticsTests(PostgresFixture fx)
    {
        _fx = fx;
        _store = fx.Log;
    }

    public Task InitializeAsync() => _fx.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private sealed class RecordingConsumer(params string[] failUntilAttempt) : EventConsumer<CommentChanged>
    {
        public List<(CommentChanged Evt, int Attempt)> Seen { get; } = [];

        protected override Task HandleAsync(CommentChanged evt, int attempt, long causationId, CancellationToken ct)
        {
            Seen.Add((evt, attempt));
            if (attempt < failUntilAttempt.Length + 1 && failUntilAttempt[attempt - 1] == "fail")
                throw new InvalidOperationException("boom");
            return Task.CompletedTask;
        }
    }

    private async Task<string> PumpOnceAsync(EventQueueStore store, IEventConsumer consumer, int maxAttempts = 5)
    {
        var claimed = await store.ClaimAsync(consumer.Consumes.Select(EventRegistry.TypeName).ToArray(), 10,
            TimeSpan.FromSeconds(1), CancellationToken.None);
        foreach (var c in claimed)
        {
            try
            {
                await consumer.HandleAsync(c.Event, c.Attempt, c.Id, CancellationToken.None);
                await store.AckAsync(c.Id, CancellationToken.None);
            }
            catch (Exception ex)
            {
                await store.FailAsync(c.Id, ex.ToString(), maxAttempts, CancellationToken.None);
            }
        }

        return claimed.Count > 0 ? "processed" : "idle";
    }

    [Fact]
    public async Task Handler_failure_is_redelivered_with_growing_attempt()
    {
        var consumer = new RecordingConsumer("fail", "ok");
        await _store.AppendAsync(new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 10, Author = "a", Body = "b", Deleted = false }, CancellationToken.None);

        await PumpOnceAsync(_store, consumer); // attempt 1 fails
        await _fx.ExpireClaimsAsync();
        await PumpOnceAsync(_store, consumer); // attempt 2 succeeds

        Assert.Equal([(10, 1), (10, 2)], consumer.Seen.Select(s => (s.Evt.CommentId, s.Attempt)).ToList());
        Assert.Equal(0, await _fx.PendingCountAsync());
    }

    [Fact]
    public async Task Event_moves_to_dead_letter_after_max_attempts_and_is_replayable()
    {
        var consumer = new RecordingConsumer("fail", "fail", "fail");
        await _store.AppendAsync(new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 10, Author = "a", Body = "b", Deleted = false }, CancellationToken.None);

        for (var i = 0; i < 3; i++)
        {
            await _fx.ExpireClaimsAsync();
            await PumpOnceAsync(_store, consumer, maxAttempts: 3);
        }

        var dead = await _store.ListDeadLettersAsync(10, CancellationToken.None);
        Assert.Single(dead);
        Assert.Equal(3, dead[0].Attempts);
        Assert.Equal(0, await _fx.PendingCountAsync());

        var replayed = await _store.ReplayDeadLetterAsync(dead[0].Id, CancellationToken.None);
        Assert.True(replayed);
        Assert.Equal(1, await _fx.PendingCountAsync());
    }

    [Fact]
    public async Task The_runner_maps_DeferredDeliveryException_to_a_defer_with_no_attempt_cost()
    {
        // the runner mapping (ADR-0010 amendment #106): the handler declines "not yet" —
        // the runner releases the event unprocessed, restores the claim's attempt, and the
        // event re-claims fresh. This is the loop-level seam the store test cannot cover:
        // the catch order and the DeferAsync call live in the runner.
        var id = await _store.AppendAsync(
            new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 10, Author = "a", Body = "b", Deleted = false }, CancellationToken.None);
        var consumer = new DeferringConsumer();
        var options = new FixedOptionsMonitor(new EventLogOptions
        {
            PollIntervalSeconds = 1,
            VisibilityTimeoutSeconds = 300,
            MaxAttempts = 5,
            Batch = 10,
        });
        var runner = new EventConsumerRunner<DeferringConsumer>(
            consumer, _store, options, NullLogger<EventConsumerRunner<DeferringConsumer>>.Instance);
        using var cts = new CancellationTokenSource();

        await runner.StartAsync(cts.Token);
        try
        {
            // the loop claims (attempts 1), the handler defers, the runner releases — the
            // delivery row settles at attempts 0 with a not_before a minute out
            var deferred = false;
            for (var i = 0; i < 50 && !deferred; i++)
            {
                deferred = consumer.Seen.Count > 0 && await DeliveryAttemptsAsync(id) == 0;
                if (!deferred) await Task.Delay(100, cts.Token);
            }
            Assert.True(deferred, "the runner never deferred the event");
            Assert.Single(consumer.Seen);
        }
        finally
        {
            await runner.StopAsync(cts.Token);
        }

        // the deferred event is live and attempts-untouched: the next claim is attempt 1
        await _fx.ExpireDefersAsync();
        var reclaimed = await _store.ClaimAsync(["CommentChanged"], 10, TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Single(reclaimed);
        Assert.Equal(1, reclaimed[0].Attempt);
    }

    private async Task<int> DeliveryAttemptsAsync(long id)
    {
        await using var cmd = _fx.DataSource.CreateCommand(
            "SELECT attempts FROM events WHERE id = @id");
        cmd.Parameters.AddWithValue("id", id);
        return (int)(await cmd.ExecuteScalarAsync(CancellationToken.None))!;
    }

    private sealed class FixedOptionsMonitor(EventLogOptions options) : IOptionsMonitor<EventLogOptions>
    {
        public EventLogOptions CurrentValue => options;
        public EventLogOptions Get(string? name) => options;
        public IDisposable? OnChange(Action<EventLogOptions, string?> listener) => null;
    }

    private sealed class DeferringConsumer : EventConsumer<CommentChanged>
    {
        public List<int> Seen { get; } = [];

        protected override Task HandleAsync(CommentChanged evt, int attempt, long causationId, CancellationToken ct)
        {
            Seen.Add(attempt);
            throw new DeferredDeliveryException();
        }
    }

    [Fact]
    public async Task Stream_head_of_line_blocks_later_events()
    {
        var consumer = new RecordingConsumer("fail"); // always fails attempt 1
        await _store.AppendAsync(new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 10, Author = "a", Body = "b", Deleted = false }, CancellationToken.None);
        await _store.AppendAsync(new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 11, Author = "a", Body = "b", Deleted = false }, CancellationToken.None);

        var delivered = await PumpOnceAsync(_store, consumer); // claims the head only

        Assert.Single(consumer.Seen);
        Assert.Equal(10, consumer.Seen[0].Evt.CommentId);
        await _fx.ExpireClaimsAsync();
        // the failed head is claimable again; the second event stays blocked behind it
        var secondClaim = await _store.ClaimAsync(["CommentChanged"], 10, TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Single(secondClaim);
        Assert.Equal(10, ((CommentChanged)secondClaim[0].Event).CommentId);
        _ = delivered;
    }

    [Fact]
    public async Task Parallel_streams_do_not_block_each_other()
    {
        var consumer = new RecordingConsumer("fail"); // head of stream 1 fails
        await _store.AppendAsync(new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 10, Author = "a", Body = "b", Deleted = false }, CancellationToken.None);
        await _store.AppendAsync(new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 2, CommentId = 20, Author = "a", Body = "b", Deleted = false }, CancellationToken.None);

        var first = await _store.ClaimAsync(["CommentChanged"], 10, TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(2, first.Count); // heads of both streams in one batch
        foreach (var c in first.Where(c => ((CommentChanged)c.Event).CommentId == 20))
            await _store.AckAsync(c.Id, CancellationToken.None);
        foreach (var c in first.Where(c => ((CommentChanged)c.Event).CommentId == 10))
            await _store.FailAsync(c.Id, "boom", 5, CancellationToken.None);

        // next claim returns only stream 1's released head — stream 2 is drained, not blocked
        await _fx.ExpireClaimsAsync();
        var second = await _store.ClaimAsync(["CommentChanged"], 10, TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Single(second);
        Assert.Equal(10, ((CommentChanged)second[0].Event).CommentId);
    }

    [Fact]
    public async Task Transactional_append_commits_atomically()
    {
        var tx = await _store.BeginTransactionAsync(null, CancellationToken.None);
        await _store.AppendAsync(new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 10, Author = "a", Body = "b", Deleted = false }, tx, CancellationToken.None);
        Assert.Equal(0, await _fx.PendingCountAsync()); // nothing visible before commit

        await tx.CommitAsync(CancellationToken.None);
        Assert.Equal(1, await _fx.PendingCountAsync());
    }
}
