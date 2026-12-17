namespace Payments.Core.Domain;

public enum PaymentStatus
{
    Pending = 0,
    Authorized = 1,
    Declined = 2,
    PartiallyRefunded = 3,
    Refunded = 4
}

public enum RefundCheck
{
    Ok,
    PaymentNotRefundable,
    ExceedsRefundableAmount
}

public class Payment
{
    public Guid Id { get; private set; }
    public string MerchantId { get; private set; } = default!;
    public string IdempotencyKey { get; private set; } = default!;
    public string RequestHash { get; private set; } = default!;
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = default!;
    public string CardToken { get; private set; } = default!;
    public PaymentStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }

    /// <summary>Refunds confirmed by the bank.</summary>
    public decimal RefundedAmount { get; private set; }

    /// <summary>Refunds confirmed or still in progress: what can no longer be refunded.</summary>
    public decimal RefundReservedAmount { get; private set; }

    /// <summary>
    /// Optimistic concurrency token, bumped on every change. Two refunds that read the same version
    /// cannot both commit: the second gets a concurrency conflict and re-checks the remaining amount.
    /// </summary>
    public int Version { get; private set; }

    public decimal RefundableAmount => Amount - RefundReservedAmount;

    private Payment() { } // EF Core

    public static Payment Create(
        string merchantId,
        string idempotencyKey,
        string requestHash,
        decimal amount,
        string currency,
        string cardToken,
        DateTimeOffset now)
    {
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount), "Amount must be positive.");
        if (decimal.Round(amount, 2) != amount)
            throw new ArgumentException("Amount cannot have more than 2 decimal places.", nameof(amount));
        currency = currency?.Trim() ?? string.Empty;
        if (currency.Length != 3)
            throw new ArgumentException("Currency must be a 3-letter ISO code.", nameof(currency));

        return new Payment
        {
            Id = Guid.NewGuid(),
            MerchantId = merchantId,
            IdempotencyKey = idempotencyKey,
            RequestHash = requestHash,
            Amount = amount,
            Currency = currency.ToUpperInvariant(),
            CardToken = cardToken.Trim(),
            Status = PaymentStatus.Pending,
            CreatedAt = now
        };
    }

    public void Authorize(DateTimeOffset now) => SetFinalStatus(PaymentStatus.Authorized, now);

    public void Decline(DateTimeOffset now) => SetFinalStatus(PaymentStatus.Declined, now);

    private void SetFinalStatus(PaymentStatus status, DateTimeOffset now)
    {
        if (Status != PaymentStatus.Pending)
            return; // already final: applying the same outcome twice must be a no-op

        Status = status;
        Touch(now);
    }

    /// <summary>
    /// Holds back <paramref name="amount"/> for a new refund. Only authorized payments can be refunded
    /// (in this demo an authorization is also the capture), and never for more than what is left.
    /// </summary>
    public RefundCheck ReserveRefund(decimal amount, DateTimeOffset now)
    {
        if (Status is not (PaymentStatus.Authorized or PaymentStatus.PartiallyRefunded))
            return RefundCheck.PaymentNotRefundable;
        if (amount > RefundableAmount)
            return RefundCheck.ExceedsRefundableAmount;

        RefundReservedAmount += amount;
        Touch(now);
        return RefundCheck.Ok;
    }

    /// <summary>The bank confirmed the refund: count it and move the payment's status on.</summary>
    public void CompleteRefund(decimal amount, DateTimeOffset now)
    {
        RefundedAmount += amount;
        Status = RefundedAmount >= Amount ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        Touch(now);
    }

    /// <summary>The bank refused the refund: give the reserved amount back.</summary>
    public void ReleaseRefund(decimal amount, DateTimeOffset now)
    {
        RefundReservedAmount = Math.Max(RefundedAmount, RefundReservedAmount - amount);
        Touch(now);
    }

    private void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        Version++;
    }
}
