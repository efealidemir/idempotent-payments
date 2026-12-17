using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Payments.Core.Data;
using Payments.Core.Domain;
using Payments.Core.Observability;

namespace Payments.Core.Services;

public record CreatePaymentRequest(decimal Amount, string Currency, string CardToken);

public enum CreatePaymentOutcome
{
    Created,
    Replayed,
    KeyReusedWithDifferentRequest
}

public record CreatePaymentResult(CreatePaymentOutcome Outcome, Payment? Payment);

public class PaymentService
{
    private readonly PaymentsDbContext _db;
    private readonly TimeProvider _clock;
    private readonly IdempotencyStore _idempotency;

    public PaymentService(PaymentsDbContext db, TimeProvider clock, IdempotencyStore? idempotency = null)
    {
        _db = db;
        _clock = clock;
        _idempotency = idempotency ?? new IdempotencyStore(db, clock);
    }

    public async Task<CreatePaymentResult> CreateAsync(
        string merchantId,
        string idempotencyKey,
        CreatePaymentRequest request,
        CancellationToken ct = default)
    {
        var requestHash = Hash(request);

        var existing = await _idempotency.FindAsync(IdempotencyScope.Payment, merchantId, idempotencyKey, ct);
        if (existing is not null)
            return await ReplayAsync(existing, requestHash, ct);

        var now = _clock.GetUtcNow();
        var payment = Payment.Create(merchantId, idempotencyKey, requestHash,
            request.Amount, request.Currency, request.CardToken, now);

        _db.Payments.Add(payment);
        var record = _idempotency.Add(IdempotencyScope.Payment, merchantId, idempotencyKey, requestHash, payment.Id);
        _db.OutboxMessages.Add(new OutboxMessage
        {
            Type = nameof(PaymentCreated),
            Payload = JsonSerializer.Serialize(
                new PaymentCreated(payment.Id, payment.MerchantId, payment.Amount, payment.Currency)),
            OccurredAt = now,
            CorrelationId = CorrelationContext.Current
        });

        try
        {
            // Payment + idempotency record + outbox row are committed atomically by a single SaveChanges.
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another request with the same key won the race (unique index on the idempotency record).
            // Forget our tracked entities and return what the winner stored.
            _db.ChangeTracker.Clear();
            var winner = await FindWinnerAsync(merchantId, idempotencyKey, ct);
            if (winner is null) throw;
            return await ReplayAsync(winner, requestHash, ct);
        }

        await _idempotency.CacheAsync(record, ct);
        return new CreatePaymentResult(CreatePaymentOutcome.Created, payment);
    }

    /// <summary>
    /// Under heavy contention SQL Server can also end our insert as a deadlock victim while the
    /// winning transaction is still committing. Look again a few times before giving up.
    /// </summary>
    private async Task<IdempotencyRecord?> FindWinnerAsync(string merchantId, string key, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var winner = await _idempotency.FindAsync(IdempotencyScope.Payment, merchantId, key, ct);
            if (winner is not null) return winner;
            await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), ct);
        }

        return null;
    }

    public Task<Payment?> GetAsync(string merchantId, Guid id, CancellationToken ct = default) =>
        _db.Payments.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id && p.MerchantId == merchantId, ct);

    private async Task<CreatePaymentResult> ReplayAsync(IdempotencyRecord record, string requestHash, CancellationToken ct)
    {
        if (record.RequestHash != requestHash)
            return new CreatePaymentResult(CreatePaymentOutcome.KeyReusedWithDifferentRequest, null);

        var payment = await _db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == record.ResourceId, ct)
                      ?? throw new InvalidOperationException($"Idempotency record points to missing payment {record.ResourceId}.");
        return new CreatePaymentResult(CreatePaymentOutcome.Replayed, payment);
    }

    public static string Hash(CreatePaymentRequest request)
    {
        // Normalize so that "eur" and "EUR", or 49.9 and 49.90, hash the same.
        var normalized = string.Create(CultureInfo.InvariantCulture,
            $"{request.Amount:0.00}|{request.Currency.Trim().ToUpperInvariant()}|{request.CardToken.Trim()}");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes);
    }
}
