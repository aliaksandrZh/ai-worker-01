using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Delivery;

namespace PiAgent.Publisher;

/// <summary>
/// The publication consumer (docs/publisher.md): key-once, one atomic GitHub mutation
/// per event; transient failures throw (EventLog redelivery), permanent ones poison
/// straight to dead-letter.
/// </summary>
public sealed class PublisherConsumer(
    IPublishMarkerStore markers,
    IGithubWriteApi github,
    IEventLog log,
    ILogger<PublisherConsumer> logger) : IEventConsumer
{
    public Type[] Consumes { get; } =
    [
        typeof(PublishComment), typeof(PublishPr), typeof(PublishReview)
    ];

    public string Name => "Publisher";

    public async Task HandleAsync(IEvent evt, int attempt, long causationId, CancellationToken ct)
    {
        switch (evt)
        {
            case PublishComment comment:
                await PublishOnceAsync(comment, comment.IdempotencyKey,
                    () => github.CreateCommentAsync(comment, ct), causationId, ct);
                break;

            case PublishPr pr:
                await PublishOnceAsync(pr, pr.IdempotencyKey,
                    async () =>
                    {
                        var prNumber = await github.CreateOrUpdatePrAsync(pr, ct);
                        // the PR's real number is a fact of the workflow: announce it before
                        // the marker is written — a crash before the marker replays the
                        // (idempotent) publish and the announcement; a crash after the
                        // marker would drop PrPublished forever (docs/eventlog.md invariant 2)
                        await log.AppendAsync(
                            new PrPublished
                            {
                                Owner = pr.Owner,
                                Repo = pr.Repo,
                                ItemNumber = pr.ItemNumber,
                                PrNumber = prNumber,
                                WorkflowId = pr.WorkflowId,
                                TaskId = pr.TaskId,
                                RunId = pr.RunId,
                                CausationId = causationId,
                            }, ct);
                        return prNumber;
                    }, causationId, ct);
                break;

            case PublishReview review:
                await PublishOnceAsync(review, review.IdempotencyKey,
                    () => github.SubmitReviewAsync(review, ct), causationId, ct);
                break;
        }
    }

    private async Task PublishOnceAsync<TEvent>(
        TEvent evt, string idempotencyKey, Func<Task<long>> publish, long causationId, CancellationToken ct)
        where TEvent : IEvent
    {
        if (await markers.ExistsAsync(idempotencyKey, ct))
        {
            logger.LogDebug("{event} already published under key {key}", typeof(TEvent).Name, idempotencyKey);
            return;
        }

        try
        {
            var artifactId = await publish();
            await markers.InsertAsync(idempotencyKey, null, ct);
            logger.LogInformation("{event} published under {key} → artifact {id}",
                typeof(TEvent).Name, idempotencyKey, artifactId);
        }
        catch (GithubPermanentException ex)
        {
            logger.LogError("permanent publication failure for {key}: {error}", idempotencyKey, ex.Message);
            // a dead PR announces its own death: the Orchestrator parks the implement Task
            // waiting on it instead of leaving it processing forever (docs/eventlog.md —
            // the dead-letter store alone carries no identity to react on)
            if (evt is PublishPr pr)
                await log.AppendAsync(
                    new PublishFailed
                    {
                        Owner = pr.Owner,
                        Repo = pr.Repo,
                        ItemNumber = pr.ItemNumber,
                        IdempotencyKey = pr.IdempotencyKey,
                        Cause = ex.Message,
                        WorkflowId = pr.WorkflowId,
                        TaskId = pr.TaskId,
                        RunId = pr.RunId,
                        CausationId = causationId,
                    }, ct);
            throw new PermanentDeliveryException($"{ex.Message} (artifact state unknown — verify on GitHub before replay)");
        }
    }
}
