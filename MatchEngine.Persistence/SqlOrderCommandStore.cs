using MatchEngine.Persistence.Mapping;
using Microsoft.EntityFrameworkCore;
using MatchEngine.Persistence.Serialization;
using System.Diagnostics;
using MatchEngine.Persistence.Diagnostics;

namespace MatchEngine.Persistence
{
    public class SqlOrderCommandStore: IIdempotentOrderCommandStore, IOrderEngineOwnership, IOrderCheckpointStore
    {
        private readonly MatchEngineDbContext _context;
        private SqlJournalOwnership? _ownership;
        private int _ownershipRequested;
        public SqlOrderCommandStore(MatchEngineDbContext context)
        {
            _context = context;
        }

        public async ValueTask<IAsyncDisposable> AcquireOwnershipAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _ownershipRequested, 1) != 0)
                throw new InvalidOperationException("A SQL store cannot be reused for another engine session.");
            _ownership = await SqlJournalOwnership.AcquireAsync(_context, cancellationToken);
            return _ownership;
        }

        private void EnsureSessionUsable()
        {
            if (Volatile.Read(ref _ownershipRequested) == 0) return;
            if (_ownership is null)
                throw new InvalidOperationException("SQL engine ownership was not acquired.");
            _ownership.EnsureOwned();
        }

        public Task AppendAsync(OrderCommand command) => AppendSequencedAsync(command);

        public async Task<long> AppendSequencedAsync(OrderCommand command)
        {
            EnsureSessionUsable();
            if (_ownership is not null && _context.Database.CurrentTransaction is not null)
                throw new InvalidOperationException("Engine appends cannot use a caller-owned transaction.");
            OrderCommandEntity entity;
            switch (command)
            {
                case SubmitOrderCommand submit:
                    entity = OrderCommandMapper.FromSubmit(submit);
                    break;

                case CancelOrderCommand cancel:
                    entity = OrderCommandMapper.FromCancel(cancel);
                    break;

                default:
                    throw new ArgumentException(
                        "Desteklenmeyen komut türü.",
                        nameof(command));
            }

            string outcome = "error";
            long startedAt = Stopwatch.GetTimestamp();
            using var activity = PersistenceMetrics.Activities.StartActivity("sql.append_command");

            try
            {
                _context.OrderCommands.Add(entity);
                _context.JournalWriteRequested = true;
                try { await _context.SaveChangesAsync(); }
                finally { _context.JournalWriteRequested = false; }

                outcome = "success";
            }

            finally
            {
                var duration = Stopwatch.GetElapsedTime(startedAt);
                PersistenceMetrics.CompleteActivity(activity, outcome);

                PersistenceMetrics.RecordOperation(
                    operation: "append_command",
                    outcome: outcome,
                    duration: duration);
            }

            _context.Entry(entity).State = EntityState.Detached;
            return entity.SequenceNumber;
        }

        public async Task<bool> IsCheckpointBoundarySafeAsync(long sequenceNumber)
        {
            EnsureSessionUsable();
            if (sequenceNumber <= 0) return false;
            return await _context.OrderCommands.AnyAsync(row => row.SequenceNumber == sequenceNumber)
                && !await _context.OrderCommands.AnyAsync(row => row.SequenceNumber <= sequenceNumber
                    && row.CommandType == OrderCommandType.Submit && row.IdempotencyKey != null && row.ResultJson == null);
        }

        public async Task SaveCheckpointAsync(OrderBookCheckpoint checkpoint)
        {
            EnsureSessionUsable();
            if (_ownership is null) throw new InvalidOperationException("Checkpoint writes require an engine ownership session.");
            if (_context.Database.CurrentTransaction is not null)
                throw new InvalidOperationException("Checkpoint writes cannot use a caller-owned transaction.");
            var started = Stopwatch.GetTimestamp();
            using var activity = PersistenceMetrics.Activities.StartActivity("sql.save_checkpoint");
            var outcome = "error";
            try
            {
                var (json, hash) = OrderBookCheckpointSerializer.Serialize(checkpoint);
                if (!await IsCheckpointBoundarySafeAsync(checkpoint.LastAppliedSequenceNumber))
                    throw new InvalidOperationException("Checkpoint boundary is absent or contains an unresolved idempotency result.");
                var entity = new OrderBookCheckpointEntity(checkpoint, json, hash);
                _context.OrderBookCheckpoints.Add(entity);
                _context.JournalWriteRequested = true;
                try { await _context.SaveChangesAsync(); }
                finally { _context.JournalWriteRequested = false; }
                _context.Entry(entity).State = EntityState.Detached;
                outcome = "success";
            }
            finally
            {
                PersistenceMetrics.CompleteActivity(activity, outcome);
                PersistenceMetrics.RecordOperation("save_checkpoint", outcome, Stopwatch.GetElapsedTime(started));
            }
        }

        public async Task<IReadOnlyList<StoredOrderBookCheckpoint>> ReadCheckpointBatchAsync(long beforeId, int batchSize)
        {
            EnsureSessionUsable();
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(beforeId);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
            return await _context.OrderBookCheckpoints.AsNoTracking().Where(row => row.Id < beforeId)
                .OrderByDescending(row => row.Id).Take(batchSize)
                .Select(row => new StoredOrderBookCheckpoint(row.Id, row.SequenceNumber, row.FormatVersion,
                    row.CreatedAtUtc, row.PayloadJson, row.PayloadHash)).ToArrayAsync();
        }

        public async Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(
                                        long afterSequenceNumber,
                                        int batchSize)
        {
            EnsureSessionUsable();
            if (afterSequenceNumber < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(afterSequenceNumber));
            }
            if (batchSize <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(batchSize));
            }

            using var activity = PersistenceMetrics.Activities.StartActivity("sql.read_batch");
            try
            {
                var entities = await _context.OrderCommands
                    .AsNoTracking()
                    .Where(entity =>
                            entity.SequenceNumber > afterSequenceNumber)
                    .OrderBy(entity => entity.SequenceNumber)
                    .Take(batchSize)
                    .ToListAsync();

                return entities
                    .Select(entity => new StoredOrderCommand(
                        entity.SequenceNumber,
                        OrderCommandMapper.ToCommand(entity),
                        entity.ResultJson is null
                            ? null
                            : SubmitOrderResultSerializer.Deserialize(entity.ResultJson)))
                    .ToArray();
            }
            catch
            {
                activity?.SetStatus(ActivityStatusCode.Error);
                throw;
            }

        }

        public async Task<SubmitOrderCommand?> FindSubmitByIdempotencyKeyAsync(
                                                            Guid idempotencyKey)
        {
            EnsureSessionUsable();
            if (idempotencyKey == Guid.Empty)
            {
                throw new ArgumentException(
                    "Idempotency anahtarı boş olamaz.",
                    nameof(idempotencyKey));
            }

            string outcome = "error";
            long startedAt = Stopwatch.GetTimestamp();
            using var activity = PersistenceMetrics.Activities.StartActivity("sql.find_submit");
            try
            {
                var entity = await _context.OrderCommands
                    .AsNoTracking()
                    .SingleOrDefaultAsync(command =>
                        command.IdempotencyKey == idempotencyKey &&
                        command.CommandType == OrderCommandType.Submit);

                var result = entity is null
                    ? null
                    : (SubmitOrderCommand)OrderCommandMapper.ToCommand(entity);

                outcome = "success";
                return result;
            }
            finally
            {
                PersistenceMetrics.RecordOperation(
                    "find_submit", outcome, Stopwatch.GetElapsedTime(startedAt));
                PersistenceMetrics.CompleteActivity(activity, outcome);
            }
        }

        public async Task SaveSubmitResultAsync(
                            Guid idempotencyKey,
                            SubmitOrderResult result)
        {
            EnsureSessionUsable();
            ArgumentNullException.ThrowIfNull(result);

            if (idempotencyKey == Guid.Empty)
            {
                throw new ArgumentException(
                    "Idempotency anahtarı boş olamaz.",
                    nameof(idempotencyKey));
            }

            if (result.OrderId == Guid.Empty || result.Trades is null)
            {
                throw new ArgumentException(
                    "Emir sonucu geçersiz.",
                    nameof(result));
            }

            string outcome = "error";
            long startedAt = Stopwatch.GetTimestamp();
            using var activity = PersistenceMetrics.Activities.StartActivity("sql.save_submit_result");
            try
            {
                var json = SubmitOrderResultSerializer.Serialize(result);

                await using var write = await SqlJournalOwnership.EnterWriteAsync(_context);

                var affectedRows = await _context.OrderCommands
                    .Where(command =>
                        command.IdempotencyKey == idempotencyKey &&
                        command.CommandType == OrderCommandType.Submit &&
                        command.OrderId == result.OrderId &&
                        command.ResultJson == null)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(command => command.ResultJson, json));

                if (affectedRows != 1)
                {
                    throw new InvalidOperationException(
                        "Sonuç kaydedilemedi. Komut bulunamadı, emir kimliği " +
                        "eşleşmedi veya sonuç daha önce kaydedildi.");
                }

                await write.CompleteAsync();

                outcome = "success";
            }
            finally
            {
                PersistenceMetrics.RecordOperation(
                    "save_submit_result", outcome, Stopwatch.GetElapsedTime(startedAt));
                PersistenceMetrics.CompleteActivity(activity, outcome);
            }
        }


        public async Task<SubmitOrderResult?> FindSubmitResultByIdempotencyKeyAsync(
                                              Guid idempotencyKey)
        {
            EnsureSessionUsable();
            if (idempotencyKey == Guid.Empty)
            {
                throw new ArgumentException(
                    "Idempotency anahtarı boş olamaz.",
                    nameof(idempotencyKey));
            }

            string outcome = "error";
            long startedAt = Stopwatch.GetTimestamp();
            using var activity = PersistenceMetrics.Activities.StartActivity("sql.find_submit_result");
            try
            {
                var entity = await _context.OrderCommands
                    .AsNoTracking()
                    .SingleOrDefaultAsync(command =>
                        command.IdempotencyKey == idempotencyKey &&
                        command.CommandType == OrderCommandType.Submit);

                if (entity is null || entity.ResultJson is null)
                {
                    outcome = "success";
                    return null;
                }

                var result = SubmitOrderResultSerializer.Deserialize(entity.ResultJson);

                if (result.OrderId != entity.OrderId)
                {
                    throw new InvalidOperationException(
                        "Kaydedilmiş sonuç ile komutun emir kimliği uyuşmuyor.");
                }

                outcome = "success";
                return result;
            }
            finally
            {
                PersistenceMetrics.RecordOperation(
                    "find_submit_result", outcome, Stopwatch.GetElapsedTime(startedAt));
                PersistenceMetrics.CompleteActivity(activity, outcome);
            }
        }
    }
}
