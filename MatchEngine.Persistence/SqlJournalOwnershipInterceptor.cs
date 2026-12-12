using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MatchEngine.Persistence;

internal sealed class SqlJournalOwnershipInterceptor : DbCommandInterceptor
{
    private static void Guard(DbCommand command, CommandEventData data) =>
        (data.Context as MatchEngineDbContext)?.JournalOwnership?.Guard(command);

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result)
    { Guard(command, eventData); return result; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    { Guard(command, eventData); return ValueTask.FromResult(result); }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command,
        CommandEventData eventData, InterceptionResult<int> result)
    { Guard(command, eventData); return result; }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    { Guard(command, eventData); return ValueTask.FromResult(result); }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command,
        CommandEventData eventData, InterceptionResult<object> result)
    { Guard(command, eventData); return result; }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    { Guard(command, eventData); return ValueTask.FromResult(result); }

    private static void ObserveFailure(CommandErrorEventData eventData)
    {
        if (eventData.Exception is SqlException { Number: 51002 })
            (eventData.Context as MatchEngineDbContext)?.JournalOwnership?.Lose();
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData) => ObserveFailure(eventData);
    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData,
        CancellationToken cancellationToken = default)
    { ObserveFailure(eventData); return Task.CompletedTask; }
}

internal sealed class SqlJournalConnectionInterceptor : DbConnectionInterceptor
{
    public override InterceptionResult ConnectionOpening(DbConnection connection,
        ConnectionEventData eventData, InterceptionResult result)
    {
        (eventData.Context as MatchEngineDbContext)?.JournalOwnership?.RejectReopen();
        return result;
    }

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
        ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(ConnectionOpening(connection, eventData, result));
}

// Acquire standalone append transactions at EF's saving boundary, after earlier validation
// interceptors. A failing in-memory SavingChanges interceptor must not require a SQL connection.
internal sealed class SqlJournalSaveInterceptor : SaveChangesInterceptor
{
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is MatchEngineDbContext { JournalWriteRequested: true } context)
            context.PendingJournalWrite = await SqlJournalOwnership.EnterWriteAsync(context);
        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
        int result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is MatchEngineDbContext context && context.PendingJournalWrite is { } write)
        {
            context.PendingJournalWrite = null;
            try { await write.CompleteAsync(); }
            finally { await write.DisposeAsync(); }
        }
        return result;
    }

    private static async Task ReleaseFailedWriteAsync(DbContextEventData eventData)
    {
        if (eventData.Context is MatchEngineDbContext context && context.PendingJournalWrite is { } write)
        {
            context.PendingJournalWrite = null;
            await write.DisposeAsync();
        }
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default) => ReleaseFailedWriteAsync(eventData);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData,
        CancellationToken cancellationToken = default) => ReleaseFailedWriteAsync(eventData);
}
