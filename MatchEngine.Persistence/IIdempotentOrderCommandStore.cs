namespace MatchEngine.Persistence;

public interface IIdempotentOrderCommandStore : IOrderCommandStore
{
    Task<SubmitOrderCommand?> FindSubmitByIdempotencyKeyAsync(
        Guid idempotencyKey);

    Task<SubmitOrderResult?> FindSubmitResultByIdempotencyKeyAsync(
        Guid idempotencyKey);

    Task SaveSubmitResultAsync(
        Guid idempotencyKey,
        SubmitOrderResult result);
}