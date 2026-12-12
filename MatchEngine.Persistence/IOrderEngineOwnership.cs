namespace MatchEngine.Persistence;

// Store decorators must forward this lifecycle when their inner store requires ownership.
public interface IOrderEngineOwnership
{
    ValueTask<IAsyncDisposable> AcquireOwnershipAsync(CancellationToken cancellationToken = default);
}
