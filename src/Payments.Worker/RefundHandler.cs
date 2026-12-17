using Microsoft.EntityFrameworkCore;
using Payments.Core.Data;
using Payments.Core.Domain;

namespace Payments.Worker;

public interface IBankRefunder
{
    /// <summary>Asks the acquirer to send the money back. The refund id is the bank-side idempotency key.</summary>
    Task<bool> RefundAsync(RefundRequested refund, string cardToken, CancellationToken ct);
}

/// <summary>Stands in for a real acquirer. Refuses refunds to the test card "tok_refund_declined".</summary>
public class FakeBankRefunder : IBankRefunder
{
    public const string DecliningCardToken = "tok_refund_declined";

    public async Task<bool> RefundAsync(RefundRequested refund, string cardToken, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100), ct); // simulated network latency
        return cardToken != DecliningCardToken;
    }
}

/// <summary>
/// Processes a requested refund exactly once per message: asks the bank, then records the outcome on
/// the refund and the payment together with the "processed" marker, in one transaction.
/// </summary>
public class RefundHandler
{
    public const string ConsumerName = "refund-processing";

    private readonly PaymentsDbContext _db;
    private readonly IBankRefunder _bank;
    private readonly TimeProvider _clock;
    private readonly ILogger<RefundHandler> _logger;

    public RefundHandler(PaymentsDbContext db, IBankRefunder bank, TimeProvider clock, ILogger<RefundHandler> logger)
    {
        _db = db;
        _bank = bank;
        _clock = clock;
        _logger = logger;
    }

    public async Task HandleAsync(Guid messageId, RefundRequested message, CancellationToken ct)
    {
        var alreadyProcessed = await _db.ProcessedMessages
            .AnyAsync(m => m.MessageId == messageId && m.Consumer == ConsumerName, ct);
        if (alreadyProcessed)
        {
            _logger.LogInformation("Duplicate message {MessageId} ignored", messageId);
            return;
        }

        var (refund, payment) = await LoadAsync(message, ct);
        if (refund is null || payment is null)
        {
            _logger.LogWarning("Refund {RefundId} or payment {PaymentId} not found", message.RefundId, message.PaymentId);
            return;
        }

        // Ask the bank once. A real acquirer must receive the refund id as its idempotency key:
        // if everything below fails after the bank said yes, a retry of the message asks again.
        bool? accepted = refund.Status == RefundStatus.Pending
            ? await _bank.RefundAsync(message, payment.CardToken, ct)
            : null;

        for (var attempt = 1; ; attempt++)
        {
            var now = _clock.GetUtcNow();
            if (accepted is not null && refund.Status == RefundStatus.Pending)
            {
                if (accepted.Value)
                {
                    refund.Succeed(now);
                    payment.CompleteRefund(refund.Amount, now);
                }
                else
                {
                    refund.Fail(now);
                    payment.ReleaseRefund(refund.Amount, now);
                }
            }

            _db.ProcessedMessages.Add(new ProcessedMessage
            {
                MessageId = messageId,
                Consumer = ConsumerName,
                ProcessedAt = now
            });

            try
            {
                await _db.SaveChangesAsync(ct);
                _logger.LogInformation(
                    "Refund {RefundId} of {Amount} {Currency} is {RefundStatus}; payment {PaymentId} is {PaymentStatus}",
                    refund.Id, refund.Amount, refund.Currency, refund.Status, payment.Id, payment.Status);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxSaveAttempts)
            {
                // The API reserved another refund on this payment meanwhile. Re-read and apply the
                // bank's answer again, without calling the bank a second time.
                _db.ChangeTracker.Clear();
                (refund, payment) = await LoadAsync(message, ct);
                if (refund is null || payment is null) return;
            }
        }
    }

    private const int MaxSaveAttempts = 10;

    private async Task<(Refund? Refund, Payment? Payment)> LoadAsync(RefundRequested message, CancellationToken ct) =>
        (await _db.Refunds.FirstOrDefaultAsync(r => r.Id == message.RefundId, ct),
         await _db.Payments.FirstOrDefaultAsync(p => p.Id == message.PaymentId, ct));
}
