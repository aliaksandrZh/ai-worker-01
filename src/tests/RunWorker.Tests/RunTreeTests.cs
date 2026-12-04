using PiAgent.Events;
using PiAgent.RunWorker;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// Provisioning wipes the run tree's spool (docs/run-session-id.md "Instance-scoped callbacks",
/// fix B): a reprovision means the previous attempt never settled, and its undelivered entries —
/// especially pre-session-id ones with no sessionId in the body — must never reach the Bridge.
/// </summary>
public sealed class RunTreeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"runtree-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void A_fresh_tree_gets_empty_spool_session_and_logs()
    {
        var runDir = RunTree.Ensure(_root, runId: 7, containerUserId: 1000, MinimalInput());

        Assert.True(Directory.Exists(Path.Combine(runDir, "spool")));
        Assert.Empty(Directory.GetFiles(Path.Combine(runDir, "spool")));
        Assert.True(File.Exists(Path.Combine(runDir, "input.json")));
    }

    [Fact]
    public void The_tree_is_named_by_the_run_guid()
    {
        // ADR-0009: the provisioning key is the Run GUID — a numeric id is only unique per
        // event-log era, while the tree outlives eras (issue #71's stale-workspace incident)
        var runDir = RunTree.Ensure(_root, runId: 7, containerUserId: 1000,
            MinimalInput() with { RunGuid = "5f8a2c1d9e4b4a6f8c3d2e1b0a9f8e7d" });

        Assert.Equal(Path.Combine(_root, "run-5f8a2c1d9e4b4a6f8c3d2e1b0a9f8e7d"), runDir);
        Assert.True(Directory.Exists(Path.Combine(runDir, "workspace")));
    }

    [Fact]
    public void A_legacy_row_without_a_run_guid_falls_back_to_the_numeric_name()
    {
        // pre-guid rows deserialize RunGuid null — they keep the legacy run-<numericId> tree
        var runDir = RunTree.Ensure(_root, runId: 7, containerUserId: 1000, MinimalInput());

        Assert.Equal(Path.Combine(_root, "run-7"), runDir);
    }

    [Fact]
    public void Reprovisioning_wipes_stale_spool_entries_and_the_terminal_marker()
    {
        var runDir = RunTree.Ensure(_root, runId: 7, containerUserId: 1000, MinimalInput());
        var spool = Path.Combine(runDir, "spool");
        File.WriteAllText(Path.Combine(spool, "000001-evt-6-cancelled.json"), """{"id":"evt-6-cancelled","route":"cancelled"}""");
        File.WriteAllText(Path.Combine(spool, ".terminal-delivered"), "");

        RunTree.Ensure(_root, runId: 7, containerUserId: 1000, MinimalInput());

        Assert.Empty(Directory.GetFiles(spool)); // the ghost terminal is gone before the Bridge boots
    }

    [Fact]
    public void The_workspace_is_kept_across_reprovisions()
    {
        var runDir = RunTree.Ensure(_root, runId: 7, containerUserId: 1000, MinimalInput());
        var keep = Path.Combine(runDir, "workspace", "keep.txt");
        File.WriteAllText(keep, "clone artifacts");

        RunTree.Ensure(_root, runId: 7, containerUserId: 1000, MinimalInput());

        Assert.True(File.Exists(keep)); // only the spool is wiped — the workspace is retry-reuse
    }

    private static RunInput MinimalInput() => new RunInput
    {
        Owner = "o", Repo = "r", ItemNumber = 27, PrNumber = null, Command = "plan",
        Profile = "azh-worker", AgentBranch = null, DefaultBranch = "main",
        ReviewHeadSha = null, SessionId = "abc123",
    };
}
