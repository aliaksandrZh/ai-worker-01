namespace PiAgent.Persistence.Entities;

public sealed class PublishMarkerEntity
{
    public required string Key { get; set; }
    public DateTime PublishedAt { get; set; }
}
