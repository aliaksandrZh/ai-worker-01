using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Events.Delivery;

namespace PiAgent.Publisher;

/// <summary>
/// The publication consumer (docs/publisher.md): key-once, one atomic GitHub mutation
/// per event; transient failures throw (EventLog redelivery), permanent ones poison
/// straight to dead-letter. Two write kinds only (T3): Status labels and system
/// notifications — the agent publishes its own content (comments, the PR) via gh.
/// </summary>
public sealed class PublisherConsumer(
    IPublishMarkerStore markers,
    IGithubWriteApi github,
    ILogger<PublisherConsumer> logger) : IEventConsumer
{
    public Type[] Consumes { get; } =
    [
        typeof(PublishComment), typeof(PublishLabel)
    ];

    public string Name => "Publisher";

    public async Task HandleAsync(IEvent evt, int attempt, long causationId, CancellationToken ct)
    {
        switch (evt)
        {
            case PublishComment comment:
                await PublishOnceAsync(comment, comment.IdempotencyKey,
                    () => github.CreateCommentAsync(comment, ct), ct);
                break;

            case PublishLabel label:
                await PublishOnceAsync(label, label.IdempotencyKey,
                    () => github.SetLabelAsync(label, ct), ct);
                break;
        }
    }

    private async Task PublishOnceAsync<TEvent>(
        TEvent evt, string idempotencyKey, Func<Task<long>> publish, CancellationToken ct)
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
            throw new PermanentDeliveryException($"{ex.Message} (artifact state unknown — verify on GitHub before replay)");
        }
    }
}
