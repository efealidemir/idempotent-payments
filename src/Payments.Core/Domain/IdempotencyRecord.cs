namespace Payments.Core.Domain;

public static class IdempotencyScope
{
    public const string Payment = "payment";
    public const string Refund = "refund";
}

/// <summary>
/// Remembers that a merchant used an idempotency key, for what request (hash) and which resource it
/// produced. Kept apart from payments and refunds so a key can expire: after <see cref="ExpiresAtUtc"/>
/// the record is deleted and the same key starts a new request, while the payment itself stays.
/// </summary>
public class IdempotencyRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Scope { get; set; } = default!;
    public string MerchantId { get; set; } = default!;
    public string Key { get; set; } = default!;
    public string RequestHash { get; set; } = default!;
    public Guid ResourceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>UTC <see cref="DateTime"/> (not DateTimeOffset) so every provider can compare it in SQL.</summary>
    public DateTime ExpiresAtUtc { get; set; }

    public bool IsExpired(DateTimeOffset now) => ExpiresAtUtc <= now.UtcDateTime;
}
