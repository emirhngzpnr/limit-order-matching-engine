using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatchEngine.Persistence;

internal sealed class SqlJournalOwnership : IAsyncDisposable
{
    // App locks are scoped by database + principal + resource. The journal mapping is fixed.
    internal const string Resource = "MatchEngine:dbo.OrderCommands:writer";
    private readonly MatchEngineDbContext _context;
    private readonly SqlConnection _connection;
    private readonly SqlRetryLogicBaseProvider _noRetry = SqlConfigurableRetryFactory.CreateNoneRetryProvider();
    private Guid _connectionId;
    private int _sessionId;
    private int _databaseId;
    private int _state; // 0 = acquiring, 1 = owned, 2 = lost, 3 = released

    private SqlJournalOwnership(MatchEngineDbContext context, SqlConnection connection)
    {
        _context = context;
        _connection = connection;
    }

    internal static async ValueTask<SqlJournalOwnership> AcquireAsync(
        MatchEngineDbContext context, CancellationToken cancellationToken)
    {
        if (context.JournalOwnership is not null)
            throw new InvalidOperationException("This context already belongs to an engine session.");
        if (context.Database.CreateExecutionStrategy().RetriesOnFailure)
            throw new InvalidOperationException("SQL engine sessions do not permit EF retry strategies.");
        if (context.Database.CurrentTransaction is not null ||
            context.Database.GetDbConnection() is not SqlConnection connection ||
            connection.State != ConnectionState.Closed)
            throw new InvalidOperationException("Ownership requires a closed SQL connection without a transaction.");

        var settings = new SqlConnectionStringBuilder(connection.ConnectionString)
        {
            Pooling = false,
            ConnectRetryCount = 0,
            MultipleActiveResultSets = false,
            Enlist = false
        };
        connection.ConnectionString = settings.ConnectionString;
        var ownership = new SqlJournalOwnership(context, connection);
        connection.RetryLogicProvider = ownership._noRetry;
        context.JournalOwnership = ownership;
        connection.StateChange += ownership.ConnectionStateChanged;
        try
        {
            // EF's explicit open pins this same connection across all recovery/store operations.
            await context.Database.OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.RetryLogicProvider = ownership._noRetry;
            command.CommandText = AcquireSql("Session") + " SELECT CONVERT(int, @@SPID), CONVERT(int, DB_ID());";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            ownership._sessionId = reader.GetInt32(0);
            ownership._databaseId = reader.GetInt32(1);
            ownership._connectionId = connection.ClientConnectionId;
            Volatile.Write(ref ownership._state, 1);
            return ownership;
        }
        catch
        {
            await ownership.DisposeAsync();
            throw;
        }
    }

    internal static string AcquireSql(string owner) => $$"""
        DECLARE @ownershipResult int;
        EXEC @ownershipResult = sys.sp_getapplock
            @Resource = N'{{Resource}}', @LockMode = 'Exclusive',
            @LockOwner = '{{owner}}', @DbPrincipal = 'public', @LockTimeout = 0;
        IF @ownershipResult < 0
            THROW 51001, 'The SQL journal already has a writer or ownership could not be acquired.', 1;
        """;

    internal void EnsureOwned()
    {
        if (Volatile.Read(ref _state) != 1 || _connection.State != ConnectionState.Open ||
            !ReferenceEquals(_connection.RetryLogicProvider, _noRetry) ||
            _connection.ClientConnectionId != _connectionId)
        {
            Lose();
            throw new InvalidOperationException("SQL journal ownership is unavailable. Restart and recover with a new context.");
        }
    }

    internal void Guard(DbCommand command)
    {
        EnsureOwned();
        if (!ReferenceEquals(command.Connection, _connection))
        {
            Lose();
            throw new InvalidOperationException("Journal commands must use the ownership connection.");
        }
        if (command is SqlCommand sqlCommand) sqlCommand.RetryLogicProvider = _noRetry;
        const string marker = "-- MatchEngine ownership guard\n";
        // Check and execute on the same server session/batch, not a separate lock connection.
        command.CommandText = marker + $$"""
            IF @@SPID <> {{_sessionId}} OR DB_ID() <> {{_databaseId}}
                OR ISNULL(APPLOCK_MODE('public', N'{{Resource}}', 'Session'), 'NoLock') <> 'Exclusive'
                THROW 51002, 'SQL journal ownership was lost.', 1;

            """ + command.CommandText;
    }

    internal void RejectReopen()
    {
        if (Volatile.Read(ref _state) != 0)
        {
            Lose();
            throw new InvalidOperationException("An engine ownership connection cannot be reopened.");
        }
    }

    internal void Lose() => Interlocked.CompareExchange(ref _state, 2, 1);

    private void ConnectionStateChanged(object? sender, StateChangeEventArgs args)
    {
        if (args.OriginalState == ConnectionState.Open && args.CurrentState != ConnectionState.Open)
            Lose();
    }

    public async ValueTask DisposeAsync()
    {
        var previous = Interlocked.Exchange(ref _state, 3);
        if (previous == 3) return;
        try
        {
            // Ending the nonpooled session releases its locks without another SQL round trip.
            // Do not issue sp_releaseapplock on a connection whose server session may be dead.
            await _context.Database.CloseConnectionAsync();
        }
        finally
        {
            _connection.StateChange -= ConnectionStateChanged;
            await _connection.CloseAsync();
            _context.JournalOwnership = null;
        }
    }

    internal static async ValueTask<WriteScope> EnterWriteAsync(MatchEngineDbContext context)
    {
        if (context.JournalOwnership is { } ownership)
        {
            ownership.EnsureOwned();
            return new WriteScope(null);
        }

        // Low-level writes outside a running engine must also respect its exclusive lock.
        // Caller-owned transactions retain the transaction lock until their own completion.
        var transaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync() : null;
        try
        {
            await context.Database.ExecuteSqlRawAsync(AcquireSql("Transaction"));
            return new WriteScope(transaction);
        }
        catch
        {
            if (transaction is not null) await transaction.DisposeAsync();
            throw;
        }
    }

    internal sealed class WriteScope(IDbContextTransaction? transaction) : IAsyncDisposable
    {
        internal Task CompleteAsync() => transaction?.CommitAsync() ?? Task.CompletedTask;
        public ValueTask DisposeAsync() => transaction?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
