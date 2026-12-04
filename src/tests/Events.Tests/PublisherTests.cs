using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using PiAgent.Events;
using PiAgent.Publisher;
using PiAgent.Publisher.Postgres;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Events.Tests;

/// <summary>
/// The publication consumer (docs/publisher.md): key-once, transient → redelivery,
/// permanent → poison (straight to dead-letter). Status labels are written through the
/// same key-once guard: exactly one write under redelivery, none for unrelated events.
/// Against the real Postgres marker store.
/// </summary>
[Collection("PostgresLog")]
public sealed class PublisherTests : IAsyncLifetime
{
    private sealed class FakeGithubApi : IGithubWriteApi
    {
        public List<PublishComment> Comments { get; } = [];
        public List<PublishPr> Prs { get; } = [];
        public List<PublishLabel> Labels { get; } = [];
        public GithubExceptionKind FailWith { get; set; } = GithubExceptionKind.None;

        public Task<long> CreateCommentAsync(PublishComment evt, CancellationToken ct)
        {
            Comments.Add(evt);
            return FailOrReturnAsync();
        }

        public Task<long> CreateOrUpdatePrAsync(PublishPr evt, CancellationToken ct)
        {
            Prs.Add(evt);
            return FailOrReturnAsync();
        }

        public Task<long> SetLabelAsync(PublishLabel evt, CancellationToken ct)
        {
            Labels.Add(evt);
            return FailOrReturnAsync();
        }

        private Task<long> FailOrReturnAsync() => FailWith switch
        {
            GithubExceptionKind.Transient => throw new GithubTransientException("rate limit", 30),
            GithubExceptionKind.Permanent => throw new GithubPermanentException("gone"),
            _ => Task.FromResult(42L),
        };
    }

    private enum GithubExceptionKind { None, Transient, Permanent }

    private readonly PostgresFixture _fx;
    private readonly FakeGithubApi _github = new();
    private readonly PostgresPublishMarkerStore _markers;
    private readonly PublisherConsumer _publisher;

    public PublisherTests(PostgresFixture fx)
    {
        _fx = fx;
        _markers = new PostgresPublishMarkerStore(fx.DataSource, NullLogger<PostgresPublishMarkerStore>.Instance);
        _publisher = new PublisherConsumer(
            _markers, _github, _fx.Log, NullLogger<PublisherConsumer>.Instance);
    }

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();
        await _fx.SeedCorrelationAsync(2, 7);
        await _fx.SeedCorrelationAsync(2, 1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<IReadOnlyList<string>> MarkerKeysAsync()
    {
        await using var cmd = _fx.DataSource.CreateCommand("SELECT key FROM publish_marker ORDER BY key");
        await using var reader = await cmd.ExecuteReaderAsync();
        var keys = new List<string>();
        while (await reader.ReadAsync())
            keys.Add(reader.GetString(0));
        return keys;
    }

    [Fact]
    public async Task Same_key_publishes_once()
    {
        var comment = new PublishComment
        {
            Owner = "o",
            Repo = "r",
            EntityNumber = 1,
            IdempotencyKey = "plan:1",
            Body = "plan",
        };
        await _publisher.HandleAsync(comment, 1, 0, CancellationToken.None);
        await _publisher.HandleAsync(comment, 2, 0, CancellationToken.None); // redelivery

        Assert.Single(_github.Comments);
        Assert.Equal(["plan:1"], await MarkerKeysAsync());
    }

    [Fact]
    public async Task Transient_failure_throws_for_redelivery()
    {
        _github.FailWith = GithubExceptionKind.Transient;
        var comment = new PublishComment
        {
            Owner = "o",
            Repo = "r",
            EntityNumber = 1,
            IdempotencyKey = "notification:1",
            Body = "n",
        };

        await Assert.ThrowsAsync<GithubTransientException>(() => _publisher.HandleAsync(comment, 1, 0, CancellationToken.None));
        Assert.Empty(await MarkerKeysAsync()); // not marked → redelivery retries
    }

    [Fact]
    public async Task Permanent_failure_poisons_the_event_without_retries()
    {
        var queue = _fx.Log;
        var id = await queue.AppendAsync(
            new PublishComment { Owner = "o", Repo = "r", EntityNumber = 1, RunId = 1, IdempotencyKey = "notification:1", Body = "n" },
            CancellationToken.None);
        _github.FailWith = GithubExceptionKind.Permanent;

        var claimed = await queue.ClaimAsync(["PublishComment"], 10, TimeSpan.FromSeconds(1), CancellationToken.None);
        try
        {
            await _publisher.HandleAsync(claimed[0].Event, 1, 0, CancellationToken.None);
            Assert.Fail("expected permanent failure");
        }
        catch (PermanentDeliveryException)
        {
            await queue.PoisonAsync(claimed[0].Id, "gone", CancellationToken.None);
        }

        var dead = await queue.ListDeadLettersAsync(10, CancellationToken.None);
        Assert.Single(dead);
        Assert.Equal(0, await _fx.PendingCountAsync()); // no retries scheduled
    }

    [Fact]
    public async Task Pr_publish_announces_the_real_pr_number()
    {
        // Case B: the review runs need the number GitHub assigned, not the item number
        var pr = new PublishPr
        {
            Kind = PublishPrKind.Create,
            Owner = "o",
            Repo = "r",
            WorkflowId = 2,
            RunId = 7,
            ItemNumber = 27,
            IdempotencyKey = "pr:1:coder:1",
            HeadBranch = "agent/1-fix",
            BaseBranch = "main",
            Title = "t",
            Body = "b",
            PrNumber = null,
        };

        await _publisher.HandleAsync(pr, 1, 0, CancellationToken.None);

        Assert.Contains(await _fx.AppendedAsync(),
            e => e is PrPublished
            {
                Owner: "o", Repo: "r", ItemNumber: 27, PrNumber: 42,
                WorkflowId: 2, RunId: 7,
            });
    }

    [Fact]
    public async Task Pr_publish_redelivery_does_not_re_announce_the_pr_number()
    {
        var pr = new PublishPr
        {
            Kind = PublishPrKind.Create,
            Owner = "o",
            Repo = "r",
            WorkflowId = 2,
            RunId = 7,
            ItemNumber = 27,
            IdempotencyKey = "pr:1:coder:1",
            HeadBranch = "agent/1-fix",
            BaseBranch = "main",
            Title = "t",
            Body = "b",
            PrNumber = null,
        };
        await _publisher.HandleAsync(pr, 1, 0, CancellationToken.None);

        await _publisher.HandleAsync(pr, 2, 0, CancellationToken.None); // redelivery

        Assert.Single((await _fx.AppendedAsync()).OfType<PrPublished>());
    }

    [Fact]
    public async Task A_permanent_pr_failure_announces_publish_failed_before_poisoning()
    {
        var pr = new PublishPr
        {
            Kind = PublishPrKind.Create,
            Owner = "o",
            Repo = "r",
            WorkflowId = 2,
            RunId = 7,
            ItemNumber = 27,
            IdempotencyKey = "pr:1:coder:1",
            HeadBranch = "agent/1-fix",
            BaseBranch = "main",
            Title = "t",
            Body = "b",
            PrNumber = null,
        };
        _github.FailWith = GithubExceptionKind.Permanent;

        await Assert.ThrowsAsync<PermanentDeliveryException>(
            () => _publisher.HandleAsync(pr, 1, 0, CancellationToken.None));

        // the death announcement carries the identity the Orchestrator parks the Workflow on
        Assert.Contains(await _fx.AppendedAsync(),
            e => e is PublishFailed
            {
                Owner: "o", Repo: "r", ItemNumber: 27, Cause: "gone",
                WorkflowId: 2, RunId: 7,
            });
    }

    [Fact]
    public async Task A_label_is_written_exactly_once_under_redelivery()
    {
        var label = new PublishLabel
        {
            Owner = "o",
            Repo = "r",
            EntityNumber = 1,
            WorkflowId = 2,
            RunId = 7,
            IdempotencyKey = "label:2:7:add:implementing",
            Label = "implementing",
            Remove = false,
        };
        await _publisher.HandleAsync(label, 1, 0, CancellationToken.None);
        await _publisher.HandleAsync(label, 2, 0, CancellationToken.None); // redelivery

        Assert.Single(_github.Labels);
        Assert.Equal(["label:2:7:add:implementing"], await MarkerKeysAsync());
    }

    [Fact]
    public async Task Unrelated_events_write_no_labels()
    {
        await _publisher.HandleAsync(new PublishComment
        {
            Owner = "o", Repo = "r", EntityNumber = 1, IdempotencyKey = "notification:1", Body = "n",
        }, 1, 0, CancellationToken.None);

        Assert.Empty(_github.Labels);
    }

    [Fact]
    public async Task A_permanent_comment_failure_announces_nothing()
    {
        _github.FailWith = GithubExceptionKind.Permanent;
        var comment = new PublishComment
        {
            Owner = "o",
            Repo = "r",
            EntityNumber = 1,
            IdempotencyKey = "notification:1",
            Body = "n",
        };

        await Assert.ThrowsAsync<PermanentDeliveryException>(
            () => _publisher.HandleAsync(comment, 1, 0, CancellationToken.None));

        // comments are best-effort: no Task waits on them, so no death announcement
        Assert.DoesNotContain(await _fx.AppendedAsync(), e => e is PublishFailed);
    }
}
