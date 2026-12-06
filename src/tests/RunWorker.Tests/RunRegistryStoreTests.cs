using Microsoft.Extensions.Logging.Abstractions;
using PiAgent.Events;
using PiAgent.RunWorker;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The durable registry side (`run_container`): the provisioning fact roundtrip, the
/// restart paths — re-admission by token and recovery of in-flight rows — and the
/// settle fact. Schema is created by the shared EF Core migration fixture.
/// </summary>
[Collection("PostgresLog")]
public sealed class RunRegistryStoreTests : IAsyncLifetime
{
    private readonly PostgresFixture _fx;
    private readonly RunRegistryStore _store;

    public Task InitializeAsync()
    {
        return ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task ResetAsync()
    {
        await _fx.ResetAsync();
        await RunContainerSchema.ResetAsync(_fx);
        await RunContainerSchema.SeedRunAsync(_fx, runId: 7, input: InputJson());
    }

    public RunRegistryStoreTests(PostgresFixture fx)
    {
        _fx = fx;
        _store = RunContainerSchema.Store(fx);
    }

    private static RunEntry Entry(long runId = 7, string token = "tok-7") => new(
        RunId: runId, WorkflowId: TestWorkflowIds.Two,
        Input: new RunInput
        {
            Owner = "o",
            Repo = "r",
            ItemNumber = 1,
            PrNumber = null,
            Command = "implement",
            Profile = "azh-worker",
            AgentBranch = "issue-7",
            DefaultBranch = "main",
            ReviewHeadSha = null,
        },
        ContainerName: "pi-session-7", Token: token, StartedUtc: new DateTime(2026, 11, 28, 10, 56, 22, DateTimeKind.Utc));

    private static string InputJson() =>
        System.Text.Json.JsonSerializer.Serialize(Entry().Input, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

    [Fact]
    public async Task The_provisioning_fact_roundtrips_and_re_admits_by_token()
    {
        var entry = Entry();
        await _store.InsertAsync(entry, containerId: "docker-abc", CancellationToken.None);

        var byToken = await _store.GetByTokenAsync("tok-7", CancellationToken.None);
        Assert.NotNull(byToken);
        Assert.Equal(entry.RunId, byToken.RunId);
        Assert.Equal(entry.Input.Profile, byToken.Input.Profile);
        Assert.Equal("docker-abc", byToken.ContainerName); // the docker id is the handle

        var unfinished = await _store.LoadUnfinishedAsync(CancellationToken.None);
        Assert.Equal([entry with { ContainerName = "docker-abc" }], unfinished);
    }

    [Fact]
    public async Task A_finished_run_is_no_longer_in_flight_nor_re_admitted()
    {
        await _store.InsertAsync(Entry(), "docker-abc", CancellationToken.None);
        await _store.MarkFinishedAsync(7, CancellationToken.None);
        await _store.MarkFinishedAsync(7, CancellationToken.None); // idempotent

        Assert.Null(await _store.GetByTokenAsync("tok-7", CancellationToken.None));
        Assert.Empty(await _store.LoadUnfinishedAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Unknown_tokens_and_missing_rows_answer_null()
    {
        Assert.Null(await _store.GetByTokenAsync("nobody", CancellationToken.None));
        await _store.MarkFinishedAsync(999, CancellationToken.None); // no row — a silent no-op
    }

    [Fact]
    public async Task An_in_flight_run_is_addressable_by_id_until_it_finishes()
    {
        await _store.InsertAsync(Entry(), "docker-abc", CancellationToken.None);
        Assert.NotNull(await _store.GetAsync(7, CancellationToken.None));

        await _store.MarkFinishedAsync(7, CancellationToken.None);

        Assert.Null(await _store.GetAsync(7, CancellationToken.None));
    }

    [Fact]
    public async Task The_workflow_vm_fact_roundtrips_and_upserts_by_workflow()
    {
        var workflow = TestWorkflowIds.Two;
        Assert.Null(await _store.GetVmAsync(workflow, CancellationToken.None));

        await _store.UpsertVmAsync(new VmEntry(workflow, "pi-vm-first", 23000), CancellationToken.None);
        var entry = await _store.GetVmAsync(workflow, CancellationToken.None);
        Assert.Equal(new VmEntry(workflow, "pi-vm-first", 23000), entry);

        // a re-registered VM (crash recovery) overwrites — one row per workflow
        await _store.UpsertVmAsync(new VmEntry(workflow, "pi-vm-first", 23001), CancellationToken.None);
        Assert.Equal(23001, (await _store.GetVmAsync(workflow, CancellationToken.None))!.Port);
        Assert.Equal(workflow, (await _store.ListVmsAsync(CancellationToken.None)).Single().WorkflowId);

        await _store.DeleteVmAsync(workflow, CancellationToken.None);
        Assert.Null(await _store.GetVmAsync(workflow, CancellationToken.None));
    }

    [Fact]
    public async Task A_workflow_vm_is_found_by_the_item_the_close_event_names()
    {
        // item_closed names owner/repo/item: the registry resolves the workflow through the
        // unique (owner, repo, item_number) key of orch_workflow
        await _store.UpsertVmAsync(new VmEntry(TestWorkflowIds.Two, "pi-vm-two", 23000), CancellationToken.None);

        var found = await _store.FindVmWorkflowIdAsync("test", "test", 2, CancellationToken.None);
        Assert.Equal(TestWorkflowIds.Two, found);

        Assert.Null(await _store.FindVmWorkflowIdAsync("test", "test", 9, CancellationToken.None));
        Assert.Null(await _store.FindVmWorkflowIdAsync("other", "repo", 2, CancellationToken.None));
    }

    [Fact]
    public async Task Unfinished_runs_are_tracked_per_workflow()
    {
        await _store.InsertAsync(Entry(), "docker-abc", CancellationToken.None);
        Assert.True(await _store.HasUnfinishedRunsAsync(TestWorkflowIds.Two, CancellationToken.None));
        Assert.False(await _store.HasUnfinishedRunsAsync(TestWorkflowIds.For(3), CancellationToken.None));

        await _store.MarkFinishedAsync(7, CancellationToken.None);

        Assert.False(await _store.HasUnfinishedRunsAsync(TestWorkflowIds.Two, CancellationToken.None));
    }
}
