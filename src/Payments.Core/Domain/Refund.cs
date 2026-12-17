namespace Payments.Core.Domain;

public enum RefundStatus
{
    Pending = 0,
    Succeeded = 1,
    Failed = 2
}

/// <summary>A full or partial refund of an authorized payment, created once per idempotency key.</summary>
public class Refund
{
    public const int MaxReasonLength = 200;

    public Guid Id { get; private set; }
    public Guid PaymentId { get; private set; }
    public string MerchantId { get; private set; } = default!;
    public string IdempotencyKey { get; private set; } = default!;
    public string RequestHash { get; private set; } = default!;
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = default!;
    public string? Reason { get; private set; }
    public RefundStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }

    private Refund() { } // EF Core

    public static Refund Create(Payment payment, string idempotencyKey, string requestHash,
        decimal amount, string? reason, DateTimeOffset now)
    {
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount), "Amount must be positive.");
        if (decimal.Round(amount, 2) != amount)
            throw new ArgumentException("Amount cannot have more than 2 decimal places.", nameof(amount));

        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (reason is { Length: > MaxReasonLength })
            throw new ArgumentException($"Reason is limited to {MaxReasonLength} characters.", nameof(reason));

        return new Refund
        {
            Id = Guid.NewGuid(),
            PaymentId = payment.Id,
            MerchantId = payment.MerchantId,
            IdempotencyKey = idempotencyKey,
            RequestHash = requestHash,
            Amount = amount,
            Currency = payment.Currency, // a refund is always in the payment's currency
            Reason = reason,
            Status = RefundStatus.Pending,
            CreatedAt = now
        };
    }

    /// <returns>false if the refund was already final (a duplicate message): nothing changes.</returns>
    public bool Succeed(DateTimeOffset now) => SetFinalStatus(RefundStatus.Succeeded, now);

    /// <returns>false if the refund was already final (a duplicate message): nothing changes.</returns>
    public bool Fail(DateTimeOffset now) => SetFinalStatus(RefundStatus.Failed, now);

    private bool SetFinalStatus(RefundStatus status, DateTimeOffset now)
    {
        if (Status != RefundStatus.Pending)
            return false;

        Status = status;
        UpdatedAt = now;
        return true;
    }
}

public record RefundRequested(Guid RefundId, Guid PaymentId, decimal Amount, string Currency);
