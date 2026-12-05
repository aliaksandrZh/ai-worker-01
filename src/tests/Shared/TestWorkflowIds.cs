namespace PiAgent.Tests.Postgres;

/// <summary>
/// Deterministic test Workflow GUIDs (ADR-0010): the fixture seeds orch_workflow rows
/// with <c>00000000-0000-0000-0000-&lt;number zero-padded to 12&gt;</c>, so a test's
/// events and its seeded parent row always agree without round-tripping the database.
/// </summary>
public static class TestWorkflowIds
{
    /// <summary>The deterministic Workflow GUID the fixture seeds for <paramref name="workflowNumber"/>.</summary>
    public static Guid For(long workflowNumber) =>
        new($"00000000-0000-0000-0000-{workflowNumber:000000000000}");

    /// <summary>The seeded default parent (workflow number 2) — the common case.</summary>
    public static readonly Guid Two = For(2);
}
