using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Payments.Core.Data;
using Payments.Core.Domain;
using Payments.Core.Services;
using Xunit;

namespace Payments.Tests;

/// <summary>
/// Two different refunds of the same payment race. Each alone fits; together they could exceed the
/// payment. The Version concurrency token must make the second one re-check what is left.
/// SQLite is used because it applies the token in the UPDATE's WHERE clause like SQL Server does.
/// </summary>
public sealed class RefundConcurrencyTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly Guid _paymentId;

    public RefundConcurrencyTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        using var db = CreateDb();
        db.Database.EnsureCreated();
        var payment = Payment.Create("merchant-1", "pay-1", "h", 100m, "EUR", "tok", DateTimeOffset.UtcNow);
        payment.Authorize(DateTimeOffset.UtcNow);
        db.Payments.Add(payment);
        db.SaveChanges();
        _paymentId = payment.Id;
    }

    public void Dispose() => _connection.Dispose();

    private PaymentsDbContext CreateDb(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(interceptors)
            .Options);

    [Fact]
    public async Task Second_refund_is_rejected_when_the_first_used_up_the_room_meanwhile()
    {
        // Both see 100 refundable; the competitor commits 60 first, so our 60 no longer fits.
        var competitor = new CommitCompetingRefundFirst(CreateDb, _paymentId, "competitor", 60m);
        await using var db = CreateDb(competitor);

        var result = await new RefundService(db, TimeProvider.System)
            .CreateAsync("merchant-1", _paymentId, "ours", new CreateRefundRequest(60m));

        await using var check = CreateDb();
        Assert.Equal(CreateRefundOutcome.ExceedsRefundableAmount, result.Outcome);
        Assert.Equal(1, await check.Refunds.CountAsync());
        Assert.Equal(40m, (await check.Payments.SingleAsync()).RefundableAmount);
    }

    [Fact]
    public async Task Second_refund_succeeds_after_the_conflict_when_it_still_fits()
    {
        var competitor = new CommitCompetingRefundFirst(CreateDb, _paymentId, "competitor", 30m);
        await using var db = CreateDb(competitor);

        var result = await new RefundService(db, TimeProvider.System)
            .CreateAsync("merchant-1", _paymentId, "ours", new CreateRefundRequest(30m));

        await using var check = CreateDb();
        Assert.Equal(CreateRefundOutcome.Created, result.Outcome);
        Assert.Equal(2, await check.Refunds.CountAsync());
        Assert.Equal(40m, (await check.Payments.SingleAsync()).RefundableAmount);
    }

    /// <summary>Simulates the other request of the race: commits its refund just before ours is saved.</summary>
    private sealed class CommitCompetingRefundFirst : SaveChangesInterceptor
    {
        private readonly Func<IInterceptor[], PaymentsDbContext> _createDb;
        private readonly Guid _paymentId;
        private readonly string _key;
        private readonly decimal _amount;
        private bool _done;

        public CommitCompetingRefundFirst(Func<IInterceptor[], PaymentsDbContext> createDb,
            Guid paymentId, string key, decimal amount)
        {
            _createDb = createDb;
            _paymentId = paymentId;
            _key = key;
            _amount = amount;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await using var other = _createDb(Array.Empty<IInterceptor>());
                var competing = await new RefundService(other, TimeProvider.System)
                    .CreateAsync("merchant-1", _paymentId, _key, new CreateRefundRequest(_amount), cancellationToken);
                Assert.Equal(CreateRefundOutcome.Created, competing.Outcome);
            }

            return result;
        }
    }
}
