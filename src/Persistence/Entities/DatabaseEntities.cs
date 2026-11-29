namespace PiAgent.Persistence.Entities;

public sealed class WorkflowEntity
{
    public long Id { get; set; }
    public required string Owner { get; set; }
    public required string Repo { get; set; }
    public long ItemNumber { get; set; }
    public string? NodeId { get; set; }
    public required string Status { get; set; }
    public bool PlanApproved { get; set; }
    public int ReviewRounds { get; set; }
    public string? AgentBranch { get; set; }
    public string? HeadSha { get; set; }
    public long? HeadPrNumber { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class TaskEntity
{
    public long Id { get; set; }
    public long WorkflowId { get; set; }
    public int Seq { get; set; }
    public required string Type { get; set; }
    public required string Status { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class RunEntity
{
    public long Id { get; set; }
    public long TaskId { get; set; }
    public required string Status { get; set; }
    public required string Input { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class EventEntity
{
    public long Id { get; set; }
    public required string Stream { get; set; }
    public required string Type { get; set; }
    public required string Payload { get; set; }
    public DateTime? NotBefore { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public DateTime? ClaimedUntil { get; set; }
    public int Attempts { get; set; }
    public long? WorkflowId { get; set; }
    public long? TaskId { get; set; }
    public long? RunId { get; set; }
    public long? CausationId { get; set; }
}

public sealed class DeadLetterEntity
{
    public long Id { get; set; }
    public required string Stream { get; set; }
    public required string Type { get; set; }
    public required string Payload { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTime DeadAt { get; set; }
    public long? WorkflowId { get; set; }
    public long? TaskId { get; set; }
    public long? RunId { get; set; }
}

public sealed class RunContainerEntity
{
    public long RunId { get; set; }
    public required string ContainerId { get; set; }
    public required string CallbackToken { get; set; }
    public long WorkflowId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

public sealed class PublishMarkerEntity
{
    public required string Key { get; set; }
    public DateTime PublishedAt { get; set; }
}
