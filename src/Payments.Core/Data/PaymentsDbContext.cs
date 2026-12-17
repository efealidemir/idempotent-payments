using Microsoft.EntityFrameworkCore;
using Payments.Core.Domain;

namespace Payments.Core.Data;

public class PaymentsDbContext : DbContext
{
    public PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : base(options) { }

    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Refund> Refunds => Set<Refund>();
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

            // The core of idempotency: one payment per merchant + key, enforced by the database.
            b.HasIndex(p => new { p.MerchantId, p.IdempotencyKey }).IsUnique();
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

            // Same rule as payments: one refund per merchant + idempotency key.
            b.HasIndex(r => new { r.MerchantId, r.IdempotencyKey }).IsUnique();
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
