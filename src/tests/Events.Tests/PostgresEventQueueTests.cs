using Npgsql;
using PiAgent.Events;
using PiAgent.Events.Postgres;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Events.Tests;

/// <summary>
/// The Postgres adapter's claim mechanics directly: claim holds an event back until the
/// visibility window passes, ack drains it, failure rides to dead-letter and replays with a
/// reset attempt counter. (Shared real-postgres fixture; the higher-level delivery semantics
/// live in DeliverySemanticsTests.)
/// </summary>
[Collection("PostgresLog")]
public sealed class PostgresEventQueueTests : IAsyncLifetime
{
    private readonly PostgresFixture _fx;
    private readonly EventQueueStore _store;

    public PostgresEventQueueTests(PostgresFixture fx)
    {
        _fx = fx;
        _store = fx.Log;
    }

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();
    }
    public Task DisposeAsync() => Task.CompletedTask;

    private static readonly string[] CommentType = ["CommentChanged"];

    [Fact]
    public async Task Appended_event_is_claimed_and_acked()
    {
        var id = await _store.AppendAsync(
            new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 10, Author = "a", Body = "b", Deleted = false }, CancellationToken.None);

        var claimed = await _store.ClaimAsync(CommentType, 10, TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Single(claimed);
        Assert.Equal(id, claimed[0].Id);
        Assert.Equal(10, Assert.IsType<CommentChanged>(claimed[0].Event).CommentId);

        // claimed_until holds it back until the visibility window passes
        var again = await _store.ClaimAsync(CommentType, 10, TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Empty(again);

        await _store.AckAsync(id, CancellationToken.None);
        var afterAck = await _store.ClaimAsync(CommentType, 10, TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Empty(afterAck);
    }

    [Fact]
    public async Task Deferred_event_is_released_without_attempt_cost_and_reclaims_after_not_before()
    {
        var id = await _store.AppendAsync(
            new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 10, Author = "a", Body = "b", Deleted = false }, CancellationToken.None);

        var claimed = await _store.ClaimAsync(CommentType, 10, TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Single(claimed);
        Assert.Equal(1, claimed[0].Attempt); // the claim incremented

        await _store.DeferAsync(id, TimeSpan.FromMinutes(1), CancellationToken.None);

        // the claim was released, but not_before holds the event back past the visibility
        // expiry — it is neither processed nor claimable
        var whileDeferred = await _store.ClaimAsync(CommentType, 10, TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Empty(whileDeferred);
        await _fx.ExpireClaimsAsync();
        Assert.Empty(await _store.ClaimAsync(CommentType, 10, TimeSpan.FromMinutes(5), CancellationToken.None));

        // the defer consumed no attempt: a later real failure still has the full budget
        await _fx.ExpireDefersAsync();
        var reclaimed = await _store.ClaimAsync(CommentType, 10, TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Single(reclaimed);
        Assert.Equal(1, reclaimed[0].Attempt);

        // the deferred event is still live — ack closes it like any other delivery
        await _store.AckAsync(id, CancellationToken.None);
        Assert.Empty(await _store.ClaimAsync(CommentType, 10, TimeSpan.FromMinutes(5), CancellationToken.None));
    }

    private static readonly string RunScheduledType = EventRegistry.TypeName(typeof(RunScheduled));

    [Fact]
    public async Task CancelPending_marks_unclaimed_unprocessed_events_of_the_stream_processed()
    {
        // an event a consumer currently holds (claimed_until in the future) must survive:
        // the handler may already be running — cancelling under it orphans its side effects
        var inFlight = await _store.AppendAsync(
            new RunScheduled { Input = RunInput(3) }, CancellationToken.None);
        Assert.NotEmpty(await _store.ClaimAsync([RunScheduledType], 10, TimeSpan.FromMinutes(5), CancellationToken.None));

        // then two unclaimed events: the one on the cancelled stream, one on another stream
        var queued = await _store.AppendAsync(
            new RunScheduled { Input = RunInput(1) }, CancellationToken.None);
        var otherStream = await _store.AppendAsync(
            new RunScheduled { Input = RunInput(2) }, CancellationToken.None);

        int cancelled;
        await using (var tx = await _store.BeginTransactionAsync(null, CancellationToken.None))
        {
            cancelled = await _store.CancelPendingAsync(
                tx, new ItemRef("o", "r", 1).Key, RunScheduledType, CancellationToken.None);
            await tx.CommitAsync(CancellationToken.None);
        }

        Assert.Equal(1, cancelled); // only the queued stream's head

        // the other stream's event and the in-flight claim survive (in-flight until visibility expiry)
        await _fx.ExpireClaimsAsync();
        var survivors = await _store.ClaimAsync([RunScheduledType], 10, TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Equal(2, survivors.Count);
        Assert.Contains(survivors, e => e.Id == otherStream);
        Assert.Contains(survivors, e => e.Id == inFlight);
        // and the cancelled one is gone for good
        Assert.DoesNotContain(survivors, e => e.Id == queued);
    }

    private static RunInput RunInput(long itemNumber) => new()
    {
        Owner = "o", Repo = "r", ItemNumber = itemNumber, PrNumber = null,
        Profile = "azh-worker", Command = "/start", AgentBranch = null,
        DefaultBranch = "main", ReviewHeadSha = null,
    };

    [Fact]
    public async Task Read_by_run_id_returns_only_that_runs_events_oldest_first()
    {
        await _fx.SeedCorrelationAsync(2, 7);
        await _fx.SeedCorrelationAsync(2, 8);
        await _fx.SeedCorrelationAsync(2, 9);

        // the read side (IEventReader, Block 3.3b): the aggregation source for one worker run
        await _store.AppendAsync(new ProgressReported
        {
            Owner = "o",
            Repo = "r",
            ItemNumber = 1,
            RunId = 7,
            Status = "grilling",
        }, CancellationToken.None);
        await _store.AppendAsync(new ProgressReported
        {
            Owner = "o",
            Repo = "r",
            ItemNumber = 1,
            RunId = 8,
            Status = "writing-spec",
        }, CancellationToken.None);
        await _store.AppendAsync(new ProgressReported
        {
            Owner = "o",
            Repo = "r",
            ItemNumber = 1,
            RunId = 7,
            Status = "implementing",
        }, CancellationToken.None);
        await _store.AppendAsync(new PrCreationReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 8, PrUrl = "https://github.com/o/r/pull/3" }, CancellationToken.None);

        var read = await _store.ReadByRunIdAsync<ProgressReported>(7, CancellationToken.None);

        Assert.Equal(2, read.Count); // only run 7's events, other runs and types excluded
        Assert.Equal("grilling", read[0].Status);
        Assert.Equal(7, read[0].RunId);
        Assert.Equal("implementing", read[1].Status); // appended order preserved
        Assert.Equal(7, read[1].RunId);
    }

    [Fact]
    public async Task Correlation_columns_reject_unknown_orchestration_ids()
    {
        await _fx.SeedCorrelationAsync(2, 7);

        await Assert.ThrowsAsync<PostgresException>(() => _store.AppendAsync(
            new RunFailed
            {
                Owner = "o", Repo = "r", ItemNumber = 1,
                WorkflowId = TestWorkflowIds.For(999), Cause = "unknown workflow",
            },
            CancellationToken.None));
        await Assert.ThrowsAsync<PostgresException>(() => _store.AppendAsync(
            new RunFailed
            {
                Owner = "o", Repo = "r", ItemNumber = 1,
                WorkflowId = TestWorkflowIds.Two, RunId = 999, Cause = "unknown run",
            },
            CancellationToken.None));
    }

    [Fact]
    public async Task Event_and_dead_letter_rows_restrict_run_deletion()
    {
        await _fx.SeedCorrelationAsync(2, 7);
        var id = await _store.AppendAsync(new RunFailed
        {
            Owner = "o", Repo = "r", ItemNumber = 1,
            WorkflowId = TestWorkflowIds.Two, RunId = 7, Cause = "permanent",
        }, CancellationToken.None);

        await using (var eventParent = _fx.DataSource.CreateCommand("DELETE FROM orch_run WHERE id = 7"))
            await Assert.ThrowsAsync<PostgresException>(() => eventParent.ExecuteNonQueryAsync());

        await _store.PoisonAsync(id, "permanent", CancellationToken.None);

        await using var deadLetterParent = _fx.DataSource.CreateCommand("DELETE FROM orch_run WHERE id = 7");
        await Assert.ThrowsAsync<PostgresException>(() => deadLetterParent.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Failed_event_redelivers_then_dead_letters_after_max_attempts()
    {
        var id = await _store.AppendAsync(
            new CommentChanged { Owner = "o", Repo = "r", ItemNumber = 1, CommentId = 10, Author = "a", Body = "b", Deleted = false }, CancellationToken.None);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var batch = await _store.ClaimAsync(CommentType, 10, TimeSpan.FromSeconds(1), CancellationToken.None);
            Assert.Single(batch); // not expired yet between attempts
            await _store.FailAsync(id, "boom", 3, CancellationToken.None);
            await _fx.ExpireClaimsAsync();
        }

        var dead = await _store.ListDeadLettersAsync(10, CancellationToken.None);
        Assert.Single(dead);
        Assert.Equal("CommentChanged", dead[0].Type);

        var replayed = await _store.ReplayDeadLetterAsync(dead[0].Id, CancellationToken.None);
        Assert.True(replayed);
        var claimed = await _store.ClaimAsync(CommentType, 10, TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Single(claimed);
        Assert.Equal(1, claimed[0].Attempt); // replay resets the counter
    }

    [Fact]
    public async Task Replay_dead_letter_restores_correlation_columns()
    {
        await _fx.SeedCorrelationAsync(2, 7);

        var id = await _store.AppendAsync(new RunFailed
        {
            Owner = "o", Repo = "r", ItemNumber = 1,
            WorkflowId = TestWorkflowIds.Two, RunId = 7, Cause = "boom",
        }, CancellationToken.None);

        await using (var payloadCommand = _fx.DataSource.CreateCommand("SELECT payload::text FROM events WHERE id = @id"))
        {
            payloadCommand.Parameters.AddWithValue("id", id);
            var payload = (string)(await payloadCommand.ExecuteScalarAsync())!;
            Assert.DoesNotContain("workflowId", payload);
            Assert.DoesNotContain("runId", payload);
        }

        var claimed = await _store.ClaimAsync([nameof(RunFailed)], 10, TimeSpan.FromMinutes(1), CancellationToken.None);
        var original = Assert.IsType<RunFailed>(Assert.Single(claimed).Event);
        Assert.Equal(TestWorkflowIds.Two, original.WorkflowId);
        Assert.Equal(7, original.RunId);
        await _store.FailAsync(id, "boom", 1, CancellationToken.None);

        var dead = Assert.Single(await _store.ListDeadLettersAsync(10, CancellationToken.None));
        Assert.True(await _store.ReplayDeadLetterAsync(dead.Id, CancellationToken.None));

        var replayed = Assert.Single(await _store.ClaimAsync(
            [nameof(RunFailed)], 10, TimeSpan.FromMinutes(1), CancellationToken.None));
        await using var cmd = _fx.DataSource.CreateCommand(
            "SELECT workflow_id, run_id FROM events WHERE id = @id");
        cmd.Parameters.AddWithValue("id", replayed.Id);
        await using var reader = await cmd.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());
        Assert.Equal(TestWorkflowIds.Two, reader.GetGuid(0));
        Assert.Equal(7, reader.GetInt64(1));
        var replayedEvent = Assert.IsType<RunFailed>(replayed.Event);
        Assert.Equal(TestWorkflowIds.Two, replayedEvent.WorkflowId);
        Assert.Equal(7, replayedEvent.RunId);
    }

    [Fact]
    public async Task Poisoned_event_preserves_correlation_columns_in_dead_letter()
    {
        await _fx.SeedCorrelationAsync(12, 17);

        var id = await _store.AppendAsync(new RunFailed
        {
            Owner = "o", Repo = "r", ItemNumber = 1,
            WorkflowId = TestWorkflowIds.For(12), RunId = 17, Cause = "permanent",
        }, CancellationToken.None);

        await _store.PoisonAsync(id, "permanent", CancellationToken.None);

        var dead = Assert.Single(await _store.ListDeadLettersAsync(10, CancellationToken.None));
        await using var cmd = _fx.DataSource.CreateCommand(
            "SELECT workflow_id, run_id FROM dead_letter WHERE id = @id");
        cmd.Parameters.AddWithValue("id", dead.Id);
        await using var reader = await cmd.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());
        Assert.Equal(TestWorkflowIds.For(12), reader.GetGuid(0));
        Assert.Equal(17, reader.GetInt64(1));
    }

    [Fact]
    public async Task Correlation_columns_follow_the_event_and_the_transaction()
    {
        await _fx.SeedCorrelationAsync(2, 7);

        // the event carries what it knows at creation (like StreamKey) — the columns follow
        var rootId = await _store.AppendAsync(new RunScheduled
        {
            RunId = 7, WorkflowId = TestWorkflowIds.Two,
            Input = new RunInput
            {
                Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = null, Command = "/start",
                Profile = "azh-worker", AgentBranch = null,
                DefaultBranch = "main", ReviewHeadSha = null,
            },
        }, CancellationToken.None);

        // an event without its own cause inherits the transaction's processed event id
        var tx = await _store.BeginTransactionAsync(99, CancellationToken.None);
        var childId = await _store.AppendAsync(new PublishComment
        {
            Owner = "o", Repo = "r", EntityNumber = 1,
            IdempotencyKey = "correlation-test", Body = "b", WorkflowId = TestWorkflowIds.Two,
        }, tx, CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);

        await using var cmd = _fx.DataSource.CreateCommand(
            "SELECT workflow_id, run_id, causation_id FROM events WHERE id = ANY(@ids) ORDER BY id");
        cmd.Parameters.AddWithValue("ids", new[] { rootId, childId });
        await using var reader = await cmd.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync()); // run_scheduled: ids from the payload itself
        Assert.Equal(TestWorkflowIds.Two, reader.GetGuid(0));
        Assert.Equal(7, reader.GetInt64(1));
        Assert.True(reader.IsDBNull(2)); // a root appended outside a transaction has no cause

        Assert.True(await reader.ReadAsync()); // publish_comment: workflow from the event
        Assert.Equal(TestWorkflowIds.Two, reader.GetGuid(0));
        Assert.True(reader.IsDBNull(1));
        Assert.Equal(99, reader.GetInt64(2)); // causation from the transaction
    }
}
