using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Payments.Core.Data;
using Payments.Core.Domain;
using Payments.Core.Services;
using Payments.Worker;
using Xunit;

namespace Payments.Tests;

public class RefundDomainTests
{
    private static Payment AuthorizedPayment(decimal amount = 100m)
    {
        var payment = Payment.Create("m", "k", "h", amount, "EUR", "tok", DateTimeOffset.UtcNow);
        payment.Authorize(DateTimeOffset.UtcNow);
        return payment;
    }

    [Fact]
    public void A_pending_payment_cannot_be_refunded()
    {
        var payment = Payment.Create("m", "k", "h", 100m, "EUR", "tok", DateTimeOffset.UtcNow);

        Assert.Equal(RefundCheck.PaymentNotRefundable, payment.ReserveRefund(10m, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_declined_payment_cannot_be_refunded()
    {
        var payment = Payment.Create("m", "k", "h", 100m, "EUR", "tok", DateTimeOffset.UtcNow);
        payment.Decline(DateTimeOffset.UtcNow);

        Assert.Equal(RefundCheck.PaymentNotRefundable, payment.ReserveRefund(10m, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Refunds_can_add_up_to_the_payment_amount_but_not_beyond()
    {
        var payment = AuthorizedPayment(100m);

        Assert.Equal(RefundCheck.Ok, payment.ReserveRefund(30m, DateTimeOffset.UtcNow));
        Assert.Equal(RefundCheck.Ok, payment.ReserveRefund(70m, DateTimeOffset.UtcNow));
        Assert.Equal(RefundCheck.ExceedsRefundableAmount, payment.ReserveRefund(0.01m, DateTimeOffset.UtcNow));
        Assert.Equal(0m, payment.RefundableAmount);
    }

    [Fact]
    public void Completed_refunds_move_the_payment_to_partially_then_fully_refunded()
    {
        var payment = AuthorizedPayment(100m);
        payment.ReserveRefund(40m, DateTimeOffset.UtcNow);
        payment.ReserveRefund(60m, DateTimeOffset.UtcNow);

        payment.CompleteRefund(40m, DateTimeOffset.UtcNow);
        Assert.Equal(PaymentStatus.PartiallyRefunded, payment.Status);

        payment.CompleteRefund(60m, DateTimeOffset.UtcNow);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Equal(100m, payment.RefundedAmount);
    }

    [Fact]
    public void A_refused_refund_gives_the_reserved_amount_back()
    {
        var payment = AuthorizedPayment(100m);
        payment.ReserveRefund(40m, DateTimeOffset.UtcNow);

        payment.ReleaseRefund(40m, DateTimeOffset.UtcNow);

        Assert.Equal(100m, payment.RefundableAmount);
        Assert.Equal(PaymentStatus.Authorized, payment.Status);
    }

    [Fact]
    public void Every_change_bumps_the_concurrency_version()
    {
        var payment = Payment.Create("m", "k", "h", 100m, "EUR", "tok", DateTimeOffset.UtcNow);
        var before = payment.Version;

        payment.Authorize(DateTimeOffset.UtcNow);
        payment.ReserveRefund(10m, DateTimeOffset.UtcNow);

        Assert.Equal(before + 2, payment.Version);
    }
}

public class RefundServiceTests
{
    private static PaymentsDbContext NewDb() =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static async Task<Payment> AddAuthorizedPaymentAsync(PaymentsDbContext db, decimal amount = 100m)
    {
        var payment = Payment.Create("merchant-1", Guid.NewGuid().ToString(), "h", amount, "EUR", "tok", DateTimeOffset.UtcNow);
        payment.Authorize(DateTimeOffset.UtcNow);
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return payment;
    }

    [Fact]
    public async Task A_refund_is_created_with_its_outbox_event()
    {
        await using var db = NewDb();
        var payment = await AddAuthorizedPaymentAsync(db);
        var service = new RefundService(db, TimeProvider.System);

        var result = await service.CreateAsync("merchant-1", payment.Id, "r-1", new CreateRefundRequest(25m, "damaged"));

        Assert.Equal(CreateRefundOutcome.Created, result.Outcome);
        Assert.Equal(RefundStatus.Pending, result.Refund!.Status);
        Assert.Equal("EUR", result.Refund.Currency);
        Assert.Equal(1, await db.OutboxMessages.CountAsync(m => m.Type == nameof(RefundRequested)));
        Assert.Equal(75m, (await db.Payments.SingleAsync()).RefundableAmount);
    }

    [Fact]
    public async Task Retrying_a_refund_returns_the_same_refund()
    {
        await using var db = NewDb();
        var payment = await AddAuthorizedPaymentAsync(db);
        var service = new RefundService(db, TimeProvider.System);

        var first = await service.CreateAsync("merchant-1", payment.Id, "r-1", new CreateRefundRequest(25m));
        var retry = await service.CreateAsync("merchant-1", payment.Id, "r-1", new CreateRefundRequest(25m));

        Assert.Equal(CreateRefundOutcome.Replayed, retry.Outcome);
        Assert.Equal(first.Refund!.Id, retry.Refund!.Id);
        Assert.Equal(1, await db.Refunds.CountAsync());
        Assert.Equal(75m, (await db.Payments.SingleAsync()).RefundableAmount); // reserved once, not twice
    }

    [Fact]
    public async Task Reusing_a_refund_key_with_another_amount_is_rejected()
    {
        await using var db = NewDb();
        var payment = await AddAuthorizedPaymentAsync(db);
        var service = new RefundService(db, TimeProvider.System);

        await service.CreateAsync("merchant-1", payment.Id, "r-1", new CreateRefundRequest(25m));
        var misuse = await service.CreateAsync("merchant-1", payment.Id, "r-1", new CreateRefundRequest(30m));

        Assert.Equal(CreateRefundOutcome.KeyReusedWithDifferentRequest, misuse.Outcome);
    }

    [Fact]
    public async Task Another_merchant_cannot_refund_the_payment()
    {
        await using var db = NewDb();
        var payment = await AddAuthorizedPaymentAsync(db);
        var service = new RefundService(db, TimeProvider.System);

        var result = await service.CreateAsync("merchant-2", payment.Id, "r-1", new CreateRefundRequest(25m));

        Assert.Equal(CreateRefundOutcome.PaymentNotFound, result.Outcome);
    }

    [Fact]
    public async Task A_refund_larger_than_what_is_left_is_rejected()
    {
        await using var db = NewDb();
        var payment = await AddAuthorizedPaymentAsync(db, 100m);
        var service = new RefundService(db, TimeProvider.System);

        await service.CreateAsync("merchant-1", payment.Id, "r-1", new CreateRefundRequest(80m));
        var tooMuch = await service.CreateAsync("merchant-1", payment.Id, "r-2", new CreateRefundRequest(30m));

        Assert.Equal(CreateRefundOutcome.ExceedsRefundableAmount, tooMuch.Outcome);
        Assert.Equal(20m, tooMuch.Payment!.RefundableAmount);
    }
}

public class RefundHandlerTests
{
    private sealed class StubBank(bool accept) : IBankRefunder
    {
        public int Calls { get; private set; }

        public Task<bool> RefundAsync(RefundRequested refund, string cardToken, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(accept);
        }
    }

    private static PaymentsDbContext NewDb(string name) =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(name).Options);

    /// <summary>An authorized payment of 100 EUR with a pending refund of <paramref name="amount"/>.</summary>
    private static async Task<RefundRequested> ArrangeAsync(string dbName, decimal amount)
    {
        await using var db = NewDb(dbName);
        var payment = Payment.Create("merchant-1", "p-1", "h", 100m, "EUR", "tok", DateTimeOffset.UtcNow);
        payment.Authorize(DateTimeOffset.UtcNow);
        db.Payments.Add(payment);
        await db.SaveChangesAsync();

        var result = await new RefundService(db, TimeProvider.System)
            .CreateAsync("merchant-1", payment.Id, "r-1", new CreateRefundRequest(amount));
        return new RefundRequested(result.Refund!.Id, payment.Id, amount, "EUR");
    }

    private static RefundHandler Handler(PaymentsDbContext db, IBankRefunder bank) =>
        new(db, bank, TimeProvider.System, NullLogger<RefundHandler>.Instance);

    [Fact]
    public async Task An_accepted_refund_succeeds_and_partially_refunds_the_payment()
    {
        var name = Guid.NewGuid().ToString();
        var message = await ArrangeAsync(name, 40m);

        await using (var db = NewDb(name))
            await Handler(db, new StubBank(accept: true)).HandleAsync(Guid.NewGuid(), message, default);

        await using var check = NewDb(name);
        Assert.Equal(RefundStatus.Succeeded, (await check.Refunds.SingleAsync()).Status);
        var payment = await check.Payments.SingleAsync();
        Assert.Equal(PaymentStatus.PartiallyRefunded, payment.Status);
        Assert.Equal(40m, payment.RefundedAmount);
    }

    [Fact]
    public async Task A_full_refund_marks_the_payment_refunded()
    {
        var name = Guid.NewGuid().ToString();
        var message = await ArrangeAsync(name, 100m);

        await using (var db = NewDb(name))
            await Handler(db, new StubBank(accept: true)).HandleAsync(Guid.NewGuid(), message, default);

        await using var check = NewDb(name);
        Assert.Equal(PaymentStatus.Refunded, (await check.Payments.SingleAsync()).Status);
    }

    [Fact]
    public async Task A_duplicate_message_does_not_refund_twice()
    {
        var name = Guid.NewGuid().ToString();
        var message = await ArrangeAsync(name, 40m);
        var messageId = Guid.NewGuid();
        var bank = new StubBank(accept: true);

        await using (var db = NewDb(name))
            await Handler(db, bank).HandleAsync(messageId, message, default);
        await using (var db = NewDb(name))
            await Handler(db, bank).HandleAsync(messageId, message, default);

        await using var check = NewDb(name);
        Assert.Equal(1, bank.Calls);
        Assert.Equal(40m, (await check.Payments.SingleAsync()).RefundedAmount);
    }

    [Fact]
    public async Task A_refused_refund_fails_and_releases_the_amount()
    {
        var name = Guid.NewGuid().ToString();
        var message = await ArrangeAsync(name, 40m);

        await using (var db = NewDb(name))
            await Handler(db, new StubBank(accept: false)).HandleAsync(Guid.NewGuid(), message, default);

        await using var check = NewDb(name);
        Assert.Equal(RefundStatus.Failed, (await check.Refunds.SingleAsync()).Status);
        var payment = await check.Payments.SingleAsync();
        Assert.Equal(PaymentStatus.Authorized, payment.Status);
        Assert.Equal(100m, payment.RefundableAmount);
    }
}
