using MatchEngine.Persistence;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Text;

namespace MatchEngine
{
    public class MatchEngineDbContext:DbContext
    {
        internal SqlJournalOwnership? JournalOwnership { get; set; }
        internal bool JournalWriteRequested { get; set; }
        internal SqlJournalOwnership.WriteScope? PendingJournalWrite { get; set; }
        private static readonly SqlJournalOwnershipInterceptor OwnershipInterceptor = new();
        private static readonly SqlJournalConnectionInterceptor ConnectionInterceptor = new();
        private static readonly SqlJournalSaveInterceptor SaveInterceptor = new();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder.AddInterceptors(OwnershipInterceptor, ConnectionInterceptor, SaveInterceptor);
            base.OnConfiguring(optionsBuilder);
        }

        public MatchEngineDbContext(DbContextOptions<MatchEngineDbContext> options) : base(options)
        {

        }

        public DbSet<OrderCommandEntity> OrderCommands => Set<OrderCommandEntity>();
        public DbSet<OrderBookCheckpointEntity> OrderBookCheckpoints => Set<OrderBookCheckpointEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<OrderBookCheckpointEntity>(entity =>
            {
                entity.HasKey(checkpoint => checkpoint.Id);
                entity.Property(checkpoint => checkpoint.PayloadJson).IsRequired();
                entity.Property(checkpoint => checkpoint.PayloadHash).HasMaxLength(32).IsRequired();
            });
            modelBuilder.Entity<OrderCommandEntity>()
                .HasIndex(command => command.SequenceNumber)
                .HasDatabaseName("IX_OrderCommands_UnresolvedSubmit")
                .IncludeProperties(command => command.ResultJson)
                .HasFilter("[CommandType] = 1 AND [IdempotencyKey] IS NOT NULL AND [ResultJson] IS NULL");
            modelBuilder.Entity<OrderCommandEntity>()
                .HasKey(command => command.SequenceNumber);

            modelBuilder.Entity<OrderCommandEntity>()
                .HasIndex(command => command.IdempotencyKey)
                .IsUnique()
                .HasFilter("[IdempotencyKey] IS NOT NULL");
        }
    }
}
