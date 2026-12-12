namespace MatchEngine.Persistence;

public sealed class OrderBookCheckpointEntity
{
    public long Id { get; private set; }
    public long SequenceNumber { get; private set; }
    public int FormatVersion { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public string PayloadJson { get; private set; } = null!;
    public byte[] PayloadHash { get; private set; } = null!;

    private OrderBookCheckpointEntity() { }

    internal OrderBookCheckpointEntity(OrderBookCheckpoint checkpoint, string json, byte[] hash)
    {
        SequenceNumber = checkpoint.LastAppliedSequenceNumber;
        FormatVersion = checkpoint.FormatVersion;
        CreatedAtUtc = checkpoint.CreatedAtUtc;
        PayloadJson = json;
        PayloadHash = hash;
    }
}
