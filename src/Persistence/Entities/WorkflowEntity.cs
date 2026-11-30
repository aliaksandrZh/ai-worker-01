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
