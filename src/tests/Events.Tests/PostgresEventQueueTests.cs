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
        await _fx.ResetCoreAsync();
        await using var cmd = _fx.DataSource.CreateCommand(
            "TRUNCATE events, dead_letter, run_container, orch_run, orch_task, orch_workflow RESTART IDENTITY");
        await cmd.ExecuteNonQueryAsync();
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
    public async Task Read_by_run_id_returns_only_that_runs_events_oldest_first()
    {
        await _fx.SeedCorrelationAsync(2, 3, 7);
        await _fx.SeedCorrelationAsync(2, 4, 8);
        await _fx.SeedCorrelationAsync(2, 1, 9);

        // the read side (IEventReader, Block 3.3b): the aggregation source for one reviewer run
        await _store.AppendAsync(new ReviewCommentsSubmitted
        {
            Owner = "o",
            Repo = "r",
            ItemNumber = 1,
            PrNumber = 1,
            RunId = 7,
            Comments = [new ReviewFinding("a.cs", 1, "major", "first")],
        }, CancellationToken.None);
        await _store.AppendAsync(new ReviewCommentsSubmitted
        {
            Owner = "o",
            Repo = "r",
            ItemNumber = 1,
            PrNumber = 1,
            RunId = 8,
            Comments = [new ReviewFinding("z.cs", 9, "minor", "other run")],
        }, CancellationToken.None);
        await _store.AppendAsync(new ReviewCommentsSubmitted
        {
            Owner = "o",
            Repo = "r",
            ItemNumber = 1,
            PrNumber = 1,
            RunId = 7,
            Comments = [new ReviewFinding("b.cs", 2, "minor", "second")],
        }, CancellationToken.None);
        await _store.AppendAsync(new BugReported { Owner = "o", Repo = "r", ItemNumber = 1, TaskId = 1, Summary = "s", ReproSteps = [], TestResults = "t" }, CancellationToken.None);

        var read = await _store.ReadByRunIdAsync<ReviewCommentsSubmitted>(7, CancellationToken.None);

        Assert.Equal(2, read.Count); // only run 7's events, other runs and types excluded
        Assert.Equal("first", read[0].Comments[0].Message);
        Assert.Equal(7, read[0].RunId);
        Assert.Equal("second", read[1].Comments[0].Message); // appended order preserved
        Assert.Equal(7, read[1].RunId);
    }

    [Fact]
    public async Task Correlation_columns_reject_unknown_orchestration_ids()
    {
        await _fx.SeedCorrelationAsync(2, 3, 7);

        await Assert.ThrowsAsync<PostgresException>(() => _store.AppendAsync(
            new RunFailed
            {
                Owner = "o", Repo = "r", ItemNumber = 1,
                WorkflowId = 999, Cause = "unknown workflow",
            },
            CancellationToken.None));
        await Assert.ThrowsAsync<PostgresException>(() => _store.AppendAsync(
            new RunFailed
            {
                Owner = "o", Repo = "r", ItemNumber = 1,
                WorkflowId = 2, TaskId = 999, Cause = "unknown task",
            },
            CancellationToken.None));
        await Assert.ThrowsAsync<PostgresException>(() => _store.AppendAsync(
            new RunFailed
            {
                Owner = "o", Repo = "r", ItemNumber = 1,
                WorkflowId = 2, TaskId = 3, RunId = 999, Cause = "unknown run",
            },
            CancellationToken.None));
    }

    [Fact]
    public async Task Event_and_dead_letter_rows_restrict_run_deletion()
    {
        await _fx.SeedCorrelationAsync(2, 3, 7);
        var id = await _store.AppendAsync(new RunFailed
        {
            Owner = "o", Repo = "r", ItemNumber = 1,
            WorkflowId = 2, TaskId = 3, RunId = 7, Cause = "permanent",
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
        await _fx.SeedCorrelationAsync(2, 3, 7);

        var id = await _store.AppendAsync(new RunFailed
        {
            Owner = "o", Repo = "r", ItemNumber = 1,
            WorkflowId = 2, TaskId = 3, RunId = 7, Cause = "boom",
        }, CancellationToken.None);

        await using (var payloadCommand = _fx.DataSource.CreateCommand("SELECT payload::text FROM events WHERE id = @id"))
        {
            payloadCommand.Parameters.AddWithValue("id", id);
            var payload = (string)(await payloadCommand.ExecuteScalarAsync())!;
            Assert.DoesNotContain("workflowId", payload);
            Assert.DoesNotContain("taskId", payload);
            Assert.DoesNotContain("runId", payload);
        }

        var claimed = await _store.ClaimAsync([nameof(RunFailed)], 10, TimeSpan.FromMinutes(1), CancellationToken.None);
        var original = Assert.IsType<RunFailed>(Assert.Single(claimed).Event);
        Assert.Equal(2, original.WorkflowId);
        Assert.Equal(3, original.TaskId);
        Assert.Equal(7, original.RunId);
        await _store.FailAsync(id, "boom", 1, CancellationToken.None);

        var dead = Assert.Single(await _store.ListDeadLettersAsync(10, CancellationToken.None));
        Assert.True(await _store.ReplayDeadLetterAsync(dead.Id, CancellationToken.None));

        var replayed = Assert.Single(await _store.ClaimAsync(
            [nameof(RunFailed)], 10, TimeSpan.FromMinutes(1), CancellationToken.None));
        await using var cmd = _fx.DataSource.CreateCommand(
            "SELECT workflow_id, task_id, run_id FROM events WHERE id = @id");
        cmd.Parameters.AddWithValue("id", replayed.Id);
        await using var reader = await cmd.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());
        Assert.Equal(2, reader.GetInt64(0));
        Assert.Equal(3, reader.GetInt64(1));
        Assert.Equal(7, reader.GetInt64(2));
        var replayedEvent = Assert.IsType<RunFailed>(replayed.Event);
        Assert.Equal(2, replayedEvent.WorkflowId);
        Assert.Equal(3, replayedEvent.TaskId);
        Assert.Equal(7, replayedEvent.RunId);
    }

    [Fact]
    public async Task Poisoned_event_preserves_correlation_columns_in_dead_letter()
    {
        await _fx.SeedCorrelationAsync(12, 13, 17);

        var id = await _store.AppendAsync(new RunFailed
        {
            Owner = "o", Repo = "r", ItemNumber = 1,
            WorkflowId = 12, TaskId = 13, RunId = 17, Cause = "permanent",
        }, CancellationToken.None);

        await _store.PoisonAsync(id, "permanent", CancellationToken.None);

        var dead = Assert.Single(await _store.ListDeadLettersAsync(10, CancellationToken.None));
        await using var cmd = _fx.DataSource.CreateCommand(
            "SELECT workflow_id, task_id, run_id FROM dead_letter WHERE id = @id");
        cmd.Parameters.AddWithValue("id", dead.Id);
        await using var reader = await cmd.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());
        Assert.Equal(12, reader.GetInt64(0));
        Assert.Equal(13, reader.GetInt64(1));
        Assert.Equal(17, reader.GetInt64(2));
    }

    [Fact]
    public async Task Correlation_columns_follow_the_event_and_the_transaction()
    {
        await _fx.SeedCorrelationAsync(2, 3, 7);

        // the event carries what it knows at creation (like StreamKey) — the columns follow
        var rootId = await _store.AppendAsync(new RunScheduled
        {
            RunId = 7, TaskId = 3, WorkflowId = 2,
            Input = new RunInput
            {
                Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = null, Command = "/plan",
                PlanCommentId = 0, Profile = "planner", AgentBranch = null,
                DefaultBranch = "main", ReviewHeadSha = null,
            },
        }, CancellationToken.None);

        // an event without its own cause inherits the transaction's processed event id
        var tx = await _store.BeginTransactionAsync(99, CancellationToken.None);
        var childId = await _store.AppendAsync(new PublishComment
        {
            Kind = PublishCommentKind.Notification,
            Owner = "o", Repo = "r", EntityNumber = 1,
            IdempotencyKey = "correlation-test", Body = "b", WorkflowId = 2,
        }, tx, CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);

        await using var cmd = _fx.DataSource.CreateCommand(
            "SELECT workflow_id, task_id, run_id, causation_id FROM events WHERE id = ANY(@ids) ORDER BY id");
        cmd.Parameters.AddWithValue("ids", new[] { rootId, childId });
        await using var reader = await cmd.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync()); // run_scheduled: ids from the payload itself
        Assert.Equal(2, reader.GetInt64(0));
        Assert.Equal(3, reader.GetInt64(1));
        Assert.Equal(7, reader.GetInt64(2));
        Assert.True(reader.IsDBNull(3)); // a root appended outside a transaction has no cause

        Assert.True(await reader.ReadAsync()); // publish_comment: workflow from the event
        Assert.Equal(2, reader.GetInt64(0));
        Assert.True(reader.IsDBNull(1));
        Assert.True(reader.IsDBNull(2));
        Assert.Equal(99, reader.GetInt64(3)); // causation from the transaction
    }
}
