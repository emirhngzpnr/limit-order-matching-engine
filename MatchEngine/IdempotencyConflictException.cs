namespace MatchEngine;

public sealed class IdempotencyConflictException : Exception
{
    public Guid IdempotencyKey { get; }

    public IdempotencyConflictException(Guid idempotencyKey)
        : base(
            "Aynı idempotency anahtarı farklı emir içeriğiyle kullanıldı.")
    {
        IdempotencyKey = idempotencyKey;
    }
}