using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MatchEngine.Persistence.Serialization;

public static class OrderBookCheckpointSerializer
{
    public static (string Json, byte[] Hash) Serialize(OrderBookCheckpoint checkpoint)
    {
        OrderBook.ValidateCheckpoint(checkpoint);
        var json = JsonSerializer.Serialize(checkpoint);
        return (json, SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    public static bool TryDeserialize(StoredOrderBookCheckpoint stored, out OrderBookCheckpoint? checkpoint)
    {
        checkpoint = null;
        if (stored.FormatVersion != OrderBookCheckpoint.CurrentFormatVersion ||
            stored.PayloadJson is null || stored.PayloadHash is null || stored.PayloadHash.Length != 32)
            return false;
        var actualHash = SHA256.HashData(Encoding.UTF8.GetBytes(stored.PayloadJson));
        if (!CryptographicOperations.FixedTimeEquals(actualHash, stored.PayloadHash)) return false;
        try
        {
            var parsed = JsonSerializer.Deserialize<OrderBookCheckpoint>(stored.PayloadJson);
            if (parsed is null || parsed.FormatVersion != stored.FormatVersion ||
                parsed.LastAppliedSequenceNumber != stored.SequenceNumber || parsed.CreatedAtUtc != stored.CreatedAtUtc)
                return false;
            OrderBook.ValidateCheckpoint(parsed);
            checkpoint = parsed;
            return true;
        }
        catch (JsonException) { return false; }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }
}
