using System.Text.Json;

namespace MatchEngine.Persistence.Serialization;

public static class SubmitOrderResultSerializer
{
    public static string Serialize(SubmitOrderResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return JsonSerializer.Serialize(result);
    }

    public static SubmitOrderResult Deserialize(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        var result = JsonSerializer.Deserialize<SubmitOrderResult>(json);

        if (result is null || result.Trades is null)
        {
            throw new InvalidOperationException(
                "Kaydedilmiş emir sonucu geçersiz.");
        }

        return result;
    }
}