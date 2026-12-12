using MatchEngine.Persistence.Mapping;
using Microsoft.EntityFrameworkCore;
using MatchEngine.Persistence.Serialization;
using System.Diagnostics;
using MatchEngine.Persistence.Diagnostics;

namespace MatchEngine.Persistence
{
    public class SqlOrderCommandStore: IIdempotentOrderCommandStore, IOrderEngineOwnership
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
        
        public async Task AppendAsync(OrderCommand command)
        {
            EnsureSessionUsable();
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

                PersistenceMetrics.RecordOperation(
                    operation: "append_command",
                    outcome: outcome,
                    duration: duration);
            }

            _context.Entry(entity).State = EntityState.Detached;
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
            }
        }
    }
}
