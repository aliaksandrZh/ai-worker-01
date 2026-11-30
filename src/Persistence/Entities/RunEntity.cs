namespace PiAgent.Persistence.Entities;

public sealed class RunEntity
{
    public long Id { get; set; }
    public long TaskId { get; set; }
    public required string Status { get; set; }
    public required string Input { get; set; }
    public DateTime CreatedAt { get; set; }
}
