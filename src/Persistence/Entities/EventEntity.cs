namespace PiAgent.Persistence.Entities;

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
    public Guid? WorkflowId { get; set; }
    public long? RunId { get; set; }
    public long? CausationId { get; set; }
}
