using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Orchestration;
using PiAgent.Orchestration.State;
using PiAgent.Persistence;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// The spec publication beat against the real consumer loop: a submitted spec publishes
/// one comment keyed on the Workflow and the Run — a resumed Run's revision publishes a
/// fresh comment instead of being deduplicated away.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowSpecsPipelineTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);
    private readonly PostgresFixture _fx;
    private IHost? _host;

    public WorkflowSpecsPipelineTests(PostgresFixture fx)
    {
        _fx = fx;
    }

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["EventLog:PollIntervalSeconds"] = "1",
            ["EventLog:VisibilityTimeoutSeconds"] = "30",
            ["EventLog:MaxAttempts"] = "3",
            ["EventLog:Batch"] = "10",
            ["Workers:Orchestrator:Enabled"] = "true",
            ["PI_AGENT_CONFIG_DIR"] = Path.Combine(
                Path.GetTempPath(), "pi-agent-workflow-tests", Guid.NewGuid().ToString("N")),
        };

        _host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(settings))
            .ConfigureServices((context, services) =>
            {
                services.AddEventLog(context.Configuration);
                WorkflowTestServices.UseSharedEventLog(services, _fx);
                services.AddPiPersistence(context.Configuration);
                services.AddOrchestrator(context.Configuration);
            })
            .Build();

        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_host is null)
            return;

        await _host.StopAsync();
        _host.Dispose();
        _host = null;
    }

    [Fact]
    public async Task Specs_submitted_publishes_one_comment_per_run()
    {
        var (workflowId, run1, _) = await SeedWorkflowAsync(202);
        var log = _host!.Services.GetRequiredService<IEventLog>();

        var run2 = await SeedRunAsync(workflowId);

        await log.AppendAsync(Specs(202, workflowId, run1, "## Spec v1"), CancellationToken.None);
        await log.AppendAsync(Specs(202, workflowId, run2, "## Spec v2"), CancellationToken.None);

        var published = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishComment>().ToArray(),
            events => events.Length == 2,
            "two PublishComment events",
            events => $"PublishComment count: {events.Length}",
            WaitTimeout);

        Assert.Equal("## Spec v1", Assert.Single(published, c => c.IdempotencyKey == $"specs:{workflowId}:{run1}").Body);
        Assert.Equal("## Spec v2", Assert.Single(published, c => c.IdempotencyKey == $"specs:{workflowId}:{run2}").Body);
    }

    private async Task<long> ProcessedSpecsCountAsync()
    {
        await using var command = _fx.DataSource.CreateCommand(
            "SELECT COUNT(*) FROM events WHERE type = 'SpecsSubmitted' AND processed_at IS NOT NULL");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // the events table carries a foreign key on run_id — runs must exist, not be fabricated
    private async Task<(long WorkflowId, long RunId, WorkflowRow Workflow)> SeedWorkflowAsync(long itemNumber)
    {
        var state = _host!.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var workflow = await state.GetOrCreateWorkflowAsync(
            new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);
        var runId = await state.CreateRunAsync(workflow.Id, RunInput(workflow), uow, CancellationToken.None);
        await uow.Events.CommitAsync(CancellationToken.None);
        return (workflow.Id, runId, workflow);
    }

    // the events table carries a foreign key on run_id — runs must exist, not be fabricated
    private async Task<long> SeedRunAsync(long workflowId)
    {
        var state = _host!.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var workflow = await state.GetWorkflowAsync(workflowId, uow, CancellationToken.None);
        var runId = await state.CreateRunAsync(workflowId, RunInput(workflow), uow, CancellationToken.None);
        await uow.Events.CommitAsync(CancellationToken.None);
        return runId;
    }

    private static RunInput RunInput(WorkflowRow workflow) => new()
    {
        Owner = workflow.Owner,
        Repo = workflow.Repo,
        ItemNumber = workflow.ItemNumber,
        Command = "start",
        PrNumber = null,
        Profile = "azh-worker",
        AgentBranch = null,
        DefaultBranch = "main",
        ReviewHeadSha = null,
        SessionId = Guid.NewGuid().ToString("N"),
    };

    private static SpecsSubmitted Specs(long itemNumber, long workflowId, long runId, string body) => new()
    {
        Owner = "workflow-tests",
        Repo = "fixture",
        ItemNumber = itemNumber,
        RunId = runId,
        WorkflowId = workflowId,
        Specs = body,
    };

    private static async Task<T> EventuallyAsync<T>(
        Func<Task<T>> read,
        Func<T, bool> predicate,
        string description,
        Func<T, string> format,
        TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        var last = default(T)!;

        do
        {
            last = await read();
            if (predicate(last))
                return last;

            // This is bounded state polling, not a timing assumption: the test proceeds
            // only after the observable database condition is satisfied.
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
        while (stopwatch.Elapsed < timeout);

        throw new TimeoutException(
            $"Timed out waiting for {description} after {timeout}. Last observation: {format(last)}");
    }
}
