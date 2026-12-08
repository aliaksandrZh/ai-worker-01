using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.RunWorker.Docker;

namespace PiAgent.RunWorker;

/// <summary>
/// The run watchdog (docs/run-worker.md invariant 3): liveness via docker inspect — a Run
/// exceeding the timeout, or exiting without a terminal callback after a grace period,
/// is settled as failed. The in-flight set is the durable registry (`run_container`).
/// </summary>
public sealed class RunWatchdog(
    RunRegistryStore registryStore,
    IContainerProvisionerSource provisioners,
    RunWorkerConsumer consumer,
    IOptionsMonitor<RunWorkerOptions> options,
    ILogger<RunWatchdog> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // the cadence is read once (a PeriodicTimer's period is fixed at start); the per-Run
        // budgets below re-read at every sweep, so an edited settings file applies live
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.CurrentValue.WatchdogPollIntervalSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "watchdog sweep failed");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        foreach (var entry in await registryStore.LoadUnfinishedAsync(ct))
        {
            try
            {
                await SweepRunAsync(entry, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // one run's substrate failure (an Incus outage, a dead VM endpoint) must not
                // blind the sweep to the other workflows' runs — the next tick retries it
                logger.LogWarning(ex, "watchdog sweep for run {run} failed", entry.RunId);
            }
        }
    }

    /// <summary>One run's liveness check. The inspect/stop substrate follows the run's
    /// workflow (ADR-0010): the host daemon (direct) or the workflow VM's daemon (incus) —
    /// an in-flight run's VM is always running here, it only stops at settle.</summary>
    internal async Task SweepRunAsync(RunEntry entry, CancellationToken ct)
    {
        // read at the point of use: an edited settings file applies from the next sweep on —
        // the operator can unstick a hung Run by raising the ceiling mid-run (ADR-0011)
        var timeout = TimeSpan.FromSeconds(options.CurrentValue.RunTimeoutSeconds);
        var grace = TimeSpan.FromSeconds(options.CurrentValue.StopGraceSeconds);
        var docker = await provisioners.ForWorkflowAsync(entry.WorkflowId, ct);
        var snapshot = await docker.GetContainerStateAsync(entry.ContainerName, ct);

        if (snapshot.State == "removed" || snapshot.State is "exited" or "dead")
        {
            // the Bridge may still be delivering the terminal callback — grace runs from the
            // container's actual exit, not the run's start (a run longer than the grace period
            // would otherwise be failed on the first sweep after exit, run 52's race)
            var reference = snapshot.FinishedAtUtc ?? entry.StartedUtc;
            if (DateTime.UtcNow - reference > grace)
            {
                await consumer.SettleOnWatchdogAsync(entry,
                    $"container {snapshot.State} without a terminal callback", ct);
            }

            return;
        }

        if (DateTime.UtcNow - entry.StartedUtc > timeout)
        {
            logger.LogWarning("run {run} exceeded the watchdog timeout — stopping", entry.RunId);
            await docker.StopAsync(entry.ContainerName, ct);
            await consumer.SettleOnWatchdogAsync(entry, "watchdog timeout", ct);
        }
    }
}
