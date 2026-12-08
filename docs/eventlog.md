# Event Log — interface contract

> The deep module behind the event-driven redesign ([ADR-0002](adr/0002-event-log.md)).
> **Interfaces only — no implementation.** The event type vocabulary is
> [flows/events.md](flows/events.md); this document fixes the delivery contract: what
> callers may rely on, what the implementation must hide.

## Interface

```csharp
namespace PiAgent.Events;

/// A typed event payload. Each type declares its own stream key —
/// consumers never deal with streams.
public interface IEvent
{
    string StreamKey { get; }
}

/// The log position of an appended event.
public interface IEventLog
{
    /// Fire-and-commit append. One INSERT; the event is visible to consumers
    /// once the call returns.
    Task<long> AppendAsync<TEvent>(TEvent evt, CancellationToken ct)
        where TEvent : IEvent;

    /// Transactional append: the event commits atomically with the caller's own
    /// state change in the same Postgres transaction. This is how a state change
    /// and the event that announces it never disagree — the outbox pattern,
    /// absorbed into the module.
    Task<long> AppendAsync<TEvent>(TEvent evt, IEventTransaction tx, CancellationToken ct)
        where TEvent : IEvent;

    /// Open a unit-of-work transaction the caller can also use for its own
    /// state change; pass it back to the transactional AppendAsync.
    Task<IEventTransaction> BeginTransactionAsync(long? causationEventId, CancellationToken ct);
}

/// A unit of orchestration work bound to the current Postgres transaction
/// (commit + the causation anchor of the events appended inside it).
public interface IEventTransaction
{
    Task CommitAsync(CancellationToken ct);
    long CausationId { get; }
}
```

Consumers never call the log to receive — they subscribe:

```csharp
/// The worker loop is inside the module. A consumer declares what it eats
/// and handles events; everything else is the EventLog's business.
public abstract class EventConsumer<TEvent> : IEventConsumer where TEvent : IEvent
{
    public Type[] Consumes { get; } = [typeof(TEvent)];

    /// attempt >= 1; attempt > 1 means a previous delivery did not finish —
    /// the handler may soften work, not skip it. causationId is the claimed
    /// event's row id (the causation anchor for everything the handler appends).
    protected abstract Task HandleAsync(TEvent evt, int attempt, long causationId, CancellationToken ct);
}
```

Wiring, one extension per module like the reference repo's `DependencyInjection.cs`:

```csharp
services.AddEventLog(configuration);                   // delivery + poll loops
services.AddEventConsumer<PublisherConsumer>(config);  // started only if Workers:{Name}:Enabled
```

## Invariants

1. **At-least-once.** A handler may see the same event more than once; handlers are
   idempotent. The `attempt` parameter says which delivery it is.
2. **Visibility timeout.** A claimed event is invisible for at most the configured
   timeout; a crashed or stalled handler's event is redelivered after it. After
   `MaxAttempts` failed deliveries the event moves to the dead-letter store; a handler
   may also declare a failure permanent (`PoisonAsync`) — the event dead-letters
   immediately, because no retry can succeed.
3. **Dead-letter is inspectable and replayable.** Parked events stay; replay re-enters
   the log with attempt reset.
4. **Strict order inside a stream, parallel across streams.** While a stream's head
   event is being processed, nothing later in that stream starts — a slow handler
   delays only its own stream until the visibility timeout releases it.
5. **Multi-instance safe.** Several instances may run the same consumer; at any moment
   at most one instance processes a given stream head. This is the claim mechanism, not
   a distributed lock the callers know about.
6. **Transactional append.** State change + announcing event commit together; no event
   may announce state that did not commit, no state change may go unannounced.
7. **Deferral is not failure.** A handler may decline the delivery **for now** by throwing
   `DeferredDeliveryException`: the runner releases the event unprocessed — `not_before`
   holds it back one poll interval, the claim's attempt is restored (deferral never
   consumes the retry budget, never dead-letters) — and the event re-claims every tick
   until the handler admits it. The handler must have made no side effects. This is the
   queueing form of "not yet" (ADR-0010 amendment #106: the VM capacity limit defers
   `run_scheduled` beyond the Active-VM ceiling); a deferred event also freezes its
   stream behind itself, per invariant 4.
8. **Cancel-pending is the one sanctioned cross-consumer mutation.** `CancelPendingAsync`
   marks the unclaimed, unprocessed events of one stream and type processed — producers
   never touch delivery state, with this exception: cancelling a queued Run whose
   `run_scheduled` sits deferred, because the stop event cannot be claimed while blocked
   behind it (ADR-0010 amendment #106). A currently-claimed event survives — its handler
   may already be running. The cancel participates in the caller's transaction.
9. **Consumers are config-gated.** `Workers:{Name}:Enabled` decides startup — per
   instance, per consumer; the code never enumerates consumers itself. Workers poll;
   latency budget = `PollIntervalSeconds`. LISTEN/NOTIFY is a future implementation swap,
   not an interface change.
10. **Batch is a config knob** (`EventLog:Batch`), no adaptive sizing.

## Configuration knobs

| Knob | Meaning |
|---|---|
| `Workers:{Name}:Enabled` | start this consumer on this instance |
| `EventLog:PollIntervalSeconds` | poll cadence for all consumers |
| `EventLog:VisibilityTimeoutSeconds` | how long a claimed event is invisible |
| `EventLog:MaxAttempts` | deliveries before dead-letter |
| `EventLog:Batch` | events claimed per loop iteration |

No defaults: a missing or invalid key is a startup error naming the key.

## What the implementation hides

Tables, claim SQL (`SKIP LOCKED`), JSON serialization, retry bookkeeping,
dead-letter storage, poison detection, clock skew. Callers see only: append, subscribe,
handle.
