namespace PiAgent.Persistence.Entities;

public sealed class TaskEntity
{
    public long Id { get; set; }
    public long WorkflowId { get; set; }
    public int Seq { get; set; }
    public required string Type { get; set; }
    public required string Status { get; set; }
    public DateTime CreatedAt { get; set; }
}
