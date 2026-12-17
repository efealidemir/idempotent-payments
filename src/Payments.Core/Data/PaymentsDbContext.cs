using Microsoft.EntityFrameworkCore;
using Payments.Core.Domain;

namespace Payments.Core.Data;

public class PaymentsDbContext : DbContext
{
    public PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : base(options) { }

    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Refund> Refunds => Set<Refund>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<ProcessedMessage> ProcessedMessages => Set<ProcessedMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Payment>(b =>
        {
            b.HasKey(p => p.Id);
            b.Property(p => p.MerchantId).HasMaxLength(64).IsRequired();
            b.Property(p => p.IdempotencyKey).HasMaxLength(128).IsRequired();
            b.Property(p => p.RequestHash).HasMaxLength(64).IsRequired();
            b.Property(p => p.Amount).HasPrecision(18, 2);
            b.Property(p => p.Currency).HasMaxLength(3).IsRequired();
            b.Property(p => p.CardToken).HasMaxLength(128).IsRequired();
            b.Property(p => p.Status).HasConversion<string>().HasMaxLength(32);
            b.Property(p => p.RefundedAmount).HasPrecision(18, 2);
            b.Property(p => p.RefundReservedAmount).HasPrecision(18, 2);
            b.Property(p => p.Version).IsConcurrencyToken();
            b.Ignore(p => p.RefundableAmount);

            // Kept for traceability; uniqueness of live keys is enforced on IdempotencyRecords,
            // so a key can be used again once it has expired.
            b.HasIndex(p => new { p.MerchantId, p.IdempotencyKey });
        });

        modelBuilder.Entity<Refund>(b =>
        {
            b.HasKey(r => r.Id);
            b.Property(r => r.MerchantId).HasMaxLength(64).IsRequired();
            b.Property(r => r.IdempotencyKey).HasMaxLength(128).IsRequired();
            b.Property(r => r.RequestHash).HasMaxLength(64).IsRequired();
            b.Property(r => r.Amount).HasPrecision(18, 2);
            b.Property(r => r.Currency).HasMaxLength(3).IsRequired();
            b.Property(r => r.Reason).HasMaxLength(Refund.MaxReasonLength);
            b.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
            b.HasOne<Payment>().WithMany().HasForeignKey(r => r.PaymentId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(r => r.PaymentId);

            b.HasIndex(r => new { r.MerchantId, r.IdempotencyKey });
        });

        modelBuilder.Entity<IdempotencyRecord>(b =>
        {
            b.HasKey(r => r.Id);
            b.Property(r => r.Scope).HasMaxLength(16).IsRequired();
            b.Property(r => r.MerchantId).HasMaxLength(64).IsRequired();
            b.Property(r => r.Key).HasMaxLength(128).IsRequired();
            b.Property(r => r.RequestHash).HasMaxLength(64).IsRequired();

            // The core of idempotency: one live record per scope + merchant + key, enforced by the database.
            b.HasIndex(r => new { r.Scope, r.MerchantId, r.Key }).IsUnique();
            b.HasIndex(r => r.ExpiresAtUtc); // for the cleanup job
        });

        modelBuilder.Entity<OutboxMessage>(b =>
        {
            b.HasKey(m => m.Id);
            b.Property(m => m.Type).HasMaxLength(128).IsRequired();
            b.Property(m => m.CorrelationId).HasMaxLength(64);
            b.HasIndex(m => m.PublishedAt);
        });

        modelBuilder.Entity<ProcessedMessage>(b =>
        {
            b.HasKey(m => new { m.MessageId, m.Consumer });
            b.Property(m => m.Consumer).HasMaxLength(64);
        });
    }
}
