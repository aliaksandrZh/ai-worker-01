namespace PiAgent.Persistence.Entities;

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
