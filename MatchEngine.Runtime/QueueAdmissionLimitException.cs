namespace MatchEngine.Runtime;

public sealed class QueueAdmissionLimitException : Exception
{
    public QueueAdmissionLimitException()
        : base("Motor kuyruğuna giriş için bekleyen istek sınırı doldu.")
    {
    }
}
