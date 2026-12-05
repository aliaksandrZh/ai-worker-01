namespace PiAgent.Persistence.Entities;

public sealed class RunContainerEntity
{
    public long RunId { get; set; }
    public required string ContainerId { get; set; }
    public required string CallbackToken { get; set; }
    public Guid WorkflowId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}
