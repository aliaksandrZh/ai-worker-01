using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace PiAgent.Events.Delivery;

/// <summary>
/// The worker loop shared by every consumer (docs/eventlog.md): poll → claim a batch →
/// handle → ack / fail. Delivery semantics live here once, not per consumer.
/// </summary>
public sealed class EventConsumerRunner<TConsumer>(
    TConsumer consumer,
    IEventQueue queue,
    IOptionsMonitor<EventLogOptions> settings,
    ILogger<EventConsumerRunner<TConsumer>> logger) : BackgroundService
    where TConsumer : IEventConsumer
{
    // read once at construction: a missing or invalid key aborts host startup naming the
    // key (ADR-0011) — the per-cycle reads below keep reload-on-change
    private readonly EventLogOptions _startupSettings = settings.CurrentValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("event consumer {consumer} started for [{types}] (poll {poll}s, batch {batch}, visibility {visibility}s, max attempts {attempts})",
            consumer.Name, string.Join(", ", consumer.Consumes.Select(EventRegistry.TypeName)),
            _startupSettings.PollIntervalSeconds, _startupSettings.Batch,
            _startupSettings.VisibilityTimeoutSeconds, _startupSettings.MaxAttempts);

        var types = consumer.Consumes.Select(EventRegistry.TypeName).ToArray();

        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = false;
            // read at the point of use: an edited settings file applies from the next cycle on
            var tuning = settings.CurrentValue;
            var interval = TimeSpan.FromSeconds(Math.Max(tuning.PollIntervalSeconds, 1));
            try
            {
                var batch = await queue.ClaimAsync(
                    types, tuning.Batch,
                    TimeSpan.FromSeconds(tuning.VisibilityTimeoutSeconds), stoppingToken);

                foreach (var claimed in batch)
                {
                    var deferred = false;
                    try
                    {
                        await consumer.HandleAsync(claimed.Event, claimed.Attempt, claimed.Id, stoppingToken);
                        await queue.AckAsync(claimed.Id, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (DeferredDeliveryException ex)
                    {
                        // "not yet": the handler made no side effects — release the event
                        // for redelivery after the poll interval, attempts intact, never
                        // dead-lettered (the queueing primitive, ADR-0010 amendment #106)
                        await queue.DeferAsync(claimed.Id, interval, stoppingToken);
                        logger.LogInformation("consumer {consumer} deferred {event}: {message}",
                            consumer.Name, claimed.Event.GetType().Name, ex.Message);
                        deferred = true;
                    }
                    catch (PermanentDeliveryException ex)
                    {
                        logger.LogError(ex, "consumer {consumer} poisoned {event}",
                            consumer.Name, claimed.Event.GetType().Name);
                        await queue.PoisonAsync(claimed.Id, ex.ToString(), stoppingToken);
                    }
                    catch (PostgresException ex) when (IsPermanentSqlState(ex.SqlState))
                    {
                        // retrying a permanent SQL failure re-runs side effects already done
                        // (e.g. a GitHub comment published before the marker insert failed)
                        logger.LogError(ex, "consumer {consumer} poisoned {event} on permanent SQL error",
                            consumer.Name, claimed.Event.GetType().Name);
                        await queue.PoisonAsync(claimed.Id, ex.ToString(), stoppingToken);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "consumer {consumer} failed {event} (attempt {attempt})",
                            consumer.Name, claimed.Event.GetType().Name, claimed.Attempt);
                        await queue.FailAsync(claimed.Id, ex.ToString(), tuning.MaxAttempts, stoppingToken);
                    }

                    if (!deferred)
                        processed = true;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "consumer {consumer} claim cycle failed", consumer.Name);
            }

            if (!processed)
                await Task.Delay(interval, stoppingToken);
        }
    }

    /// <summary>SQLSTATE classes that will fail identically on every retry:
    /// data exception, constraint violation, syntax/undefined, program limit
    /// (e.g. "index row size exceeds btree maximum"), feature not supported.
    /// Connection and serialization classes (08, 40, 53, 55, 57) stay retryable.</summary>
    private static bool IsPermanentSqlState(string sqlState) =>
        sqlState.StartsWith("22") || sqlState.StartsWith("23") ||
        sqlState.StartsWith("42") || sqlState.StartsWith("54") ||
        sqlState.StartsWith("0A");
}
