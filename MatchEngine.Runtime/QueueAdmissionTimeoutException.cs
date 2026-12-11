namespace MatchEngine.Runtime;

public sealed class QueueAdmissionTimeoutException : TimeoutException
{
    public QueueAdmissionTimeoutException()
        : base("İstek belirtilen sürede motor kuyruğuna kabul edilemedi.")
    {
    }
}
