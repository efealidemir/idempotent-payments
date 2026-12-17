using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Payments.Core.Data;
using Payments.Core.Domain;
using Payments.Core.Observability;

namespace Payments.Core.Services;

public record CreateRefundRequest(decimal Amount, string? Reason = null);

public enum CreateRefundOutcome
{
    Created,
    Replayed,
    KeyReusedWithDifferentRequest,
    PaymentNotFound,
    PaymentNotRefundable,
    ExceedsRefundableAmount
}

public record CreateRefundResult(CreateRefundOutcome Outcome, Refund? Refund = null, Payment? Payment = null);

public class RefundService
{
    /// <summary>
    /// Each concurrency conflict means the payment changed since we read it: another refund was
    /// reserved, or the worker finished one. Both are rare and short, so a bounded number of retries
    /// ends in success or in "exceeds refundable amount", not in an error the client has to handle.
    /// </summary>
    private const int MaxAttempts = 30;

    private readonly PaymentsDbContext _db;
    private readonly TimeProvider _clock;
    private readonly IdempotencyStore _idempotency;

    public RefundService(PaymentsDbContext db, TimeProvider clock, IdempotencyStore? idempotency = null)
    {
        _db = db;
        _clock = clock;
        _idempotency = idempotency ?? new IdempotencyStore(db, clock);
    }

    public async Task<CreateRefundResult> CreateAsync(
        string merchantId,
        Guid paymentId,
        string idempotencyKey,
        CreateRefundRequest request,
        CancellationToken ct = default)
    {
        var requestHash = Hash(paymentId, request);

        for (var attempt = 1; ; attempt++)
        {
            _db.ChangeTracker.Clear();

            var existing = await _idempotency.FindAsync(IdempotencyScope.Refund, merchantId, idempotencyKey, ct);
            if (existing is not null)
                return await ReplayAsync(existing, requestHash, ct);

            var payment = await _db.Payments
                .FirstOrDefaultAsync(p => p.Id == paymentId && p.MerchantId == merchantId, ct);
            if (payment is null)
                return new CreateRefundResult(CreateRefundOutcome.PaymentNotFound);

            var now = _clock.GetUtcNow();
            switch (payment.ReserveRefund(request.Amount, now))
            {
                case RefundCheck.PaymentNotRefundable:
                    return new CreateRefundResult(CreateRefundOutcome.PaymentNotRefundable, Payment: payment);
                case RefundCheck.ExceedsRefundableAmount:
                    return new CreateRefundResult(CreateRefundOutcome.ExceedsRefundableAmount, Payment: payment);
            }

            var refund = Refund.Create(payment, idempotencyKey, requestHash, request.Amount, request.Reason, now);
            _db.Refunds.Add(refund);
            var record = _idempotency.Add(IdempotencyScope.Refund, merchantId, idempotencyKey, requestHash, refund.Id);
            _db.OutboxMessages.Add(new OutboxMessage
            {
                Type = nameof(RefundRequested),
                Payload = JsonSerializer.Serialize(
                    new RefundRequested(refund.Id, payment.Id, refund.Amount, refund.Currency)),
                OccurredAt = now,
                CorrelationId = CorrelationContext.Current
            });

            try
            {
                // Payment (reserved amount + version check), refund and outbox row: one transaction.
                await _db.SaveChangesAsync(ct);
                await _idempotency.CacheAsync(record, ct);
                return new CreateRefundResult(CreateRefundOutcome.Created, refund, payment);
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
            {
                // Another refund of this payment committed since we read it: start over with fresh data.
                await Backoff(attempt, ct);
            }
            catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
            {
                // Most likely the same idempotency key won a race (unique index). Return the winner;
                // if there is none (e.g. we were a deadlock victim), try again.
                _db.ChangeTracker.Clear();
                var winner = await _idempotency.FindAsync(IdempotencyScope.Refund, merchantId, idempotencyKey, ct);
                if (winner is not null)
                    return await ReplayAsync(winner, requestHash, ct);
                if (attempt >= MaxAttempts)
                    throw;
                await Backoff(attempt, ct);
            }
        }
    }

    public Task<List<Refund>> ListAsync(string merchantId, Guid paymentId, CancellationToken ct = default) =>
        _db.Refunds.AsNoTracking()
            .Where(r => r.PaymentId == paymentId && r.MerchantId == merchantId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(ct);

    private async Task<CreateRefundResult> ReplayAsync(IdempotencyRecord record, string requestHash, CancellationToken ct)
    {
        if (record.RequestHash != requestHash)
            return new CreateRefundResult(CreateRefundOutcome.KeyReusedWithDifferentRequest);

        var refund = await _db.Refunds.AsNoTracking().FirstOrDefaultAsync(r => r.Id == record.ResourceId, ct)
                     ?? throw new InvalidOperationException($"Idempotency record points to missing refund {record.ResourceId}.");
        return new CreateRefundResult(CreateRefundOutcome.Replayed, refund);
    }

    // Small random delay so competing requests do not retry in lockstep.
    private static Task Backoff(int attempt, CancellationToken ct) =>
        Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5, 20) * Math.Min(attempt, 5)), ct);

    public static string Hash(Guid paymentId, CreateRefundRequest request)
    {
        var normalized = string.Create(CultureInfo.InvariantCulture,
            $"{paymentId:N}|{request.Amount:0.00}|{request.Reason?.Trim() ?? ""}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}
