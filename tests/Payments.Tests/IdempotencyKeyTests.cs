using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Payments.Core.Data;
using Payments.Core.Domain;
using Payments.Core.Services;
using Xunit;

namespace Payments.Tests;

public class IdempotencyKeyLifetimeTests
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private static readonly CreatePaymentRequest Request = new(49.90m, "EUR", "tok_visa_4242");

    private readonly FakeTimeProvider _clock = new();

    private static PaymentsDbContext NewDb() =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private IdempotencyStore Store(PaymentsDbContext db, IDistributedCache? cache = null) =>
        new(db, _clock, Options.Create(new IdempotencyOptions { KeyLifetime = Lifetime }), cache);

    private PaymentService Payments(PaymentsDbContext db, IDistributedCache? cache = null) =>
        new(db, _clock, Store(db, cache));

    [Fact]
    public async Task A_retry_within_the_lifetime_returns_the_same_payment()
    {
        await using var db = NewDb();
        var service = Payments(db);

        var first = await service.CreateAsync("merchant-1", "key-1", Request);
        _clock.Advance(TimeSpan.FromHours(23));
        var retry = await service.CreateAsync("merchant-1", "key-1", Request);

        Assert.Equal(CreatePaymentOutcome.Replayed, retry.Outcome);
        Assert.Equal(first.Payment!.Id, retry.Payment!.Id);
    }

    [Fact]
    public async Task After_the_lifetime_the_same_key_starts_a_new_payment()
    {
        await using var db = NewDb();
        var service = Payments(db);

        var first = await service.CreateAsync("merchant-1", "key-1", Request);
        _clock.Advance(Lifetime + TimeSpan.FromSeconds(1));
        var later = await service.CreateAsync("merchant-1", "key-1", Request);

        Assert.Equal(CreatePaymentOutcome.Created, later.Outcome);
        Assert.NotEqual(first.Payment!.Id, later.Payment!.Id);
        Assert.Equal(2, await db.Payments.CountAsync());        // the first payment is kept
        Assert.Equal(1, await db.IdempotencyRecords.CountAsync()); // its expired key was replaced
    }

    [Fact]
    public async Task An_expired_key_can_be_reused_with_a_different_body()
    {
        await using var db = NewDb();
        var service = Payments(db);

        await service.CreateAsync("merchant-1", "key-1", Request);
        _clock.Advance(Lifetime + TimeSpan.FromSeconds(1));
        var result = await service.CreateAsync("merchant-1", "key-1", Request with { Amount = 99m });

        Assert.Equal(CreatePaymentOutcome.Created, result.Outcome);
    }

    [Fact]
    public async Task Refund_keys_expire_too()
    {
        await using var db = NewDb();
        var payment = Payment.Create("merchant-1", "pay-1", "h", 100m, "EUR", "tok", _clock.GetUtcNow());
        payment.Authorize(_clock.GetUtcNow());
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        var refunds = new RefundService(db, _clock, Store(db));

        await refunds.CreateAsync("merchant-1", payment.Id, "refund-1", new CreateRefundRequest(25m));
        _clock.Advance(Lifetime + TimeSpan.FromSeconds(1));
        var later = await refunds.CreateAsync("merchant-1", payment.Id, "refund-1", new CreateRefundRequest(25m));

        Assert.Equal(CreateRefundOutcome.Created, later.Outcome);
        Assert.Equal(2, await db.Refunds.CountAsync());
        Assert.Equal(50m, later.Payment!.RefundableAmount);
    }
}

public class IdempotencyCacheTests
{
    private static readonly CreatePaymentRequest Request = new(49.90m, "EUR", "tok_visa_4242");

    private static PaymentsDbContext NewDb() =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static MemoryDistributedCache NewCache() =>
        new(Options.Create(new MemoryDistributedCacheOptions()));

    private static PaymentService Payments(PaymentsDbContext db, TimeProvider clock, IDistributedCache cache) =>
        new(db, clock, new IdempotencyStore(db, clock, cache: cache));

    [Fact]
    public async Task A_created_payment_is_cached_under_its_key()
    {
        await using var db = NewDb();
        var cache = NewCache();

        await Payments(db, TimeProvider.System, cache).CreateAsync("merchant-1", "key-1", Request);

        var cached = await cache.GetStringAsync(IdempotencyStore.CacheKey(IdempotencyScope.Payment, "merchant-1", "key-1"));
        Assert.NotNull(cached);
    }

    [Fact]
    public async Task A_retry_is_answered_from_the_cache()
    {
        await using var db = NewDb();
        var service = Payments(db, TimeProvider.System, NewCache());
        var first = await service.CreateAsync("merchant-1", "key-1", Request);

        // Remove the database record: only the cache still knows the key.
        db.IdempotencyRecords.RemoveRange(db.IdempotencyRecords);
        await db.SaveChangesAsync();

        var retry = await service.CreateAsync("merchant-1", "key-1", Request);

        Assert.Equal(CreatePaymentOutcome.Replayed, retry.Outcome);
        Assert.Equal(first.Payment!.Id, retry.Payment!.Id);
    }

    [Fact]
    public async Task An_expired_key_is_not_served_from_the_cache()
    {
        await using var db = NewDb();
        var clock = new FakeTimeProvider();
        var service = Payments(db, clock, NewCache());

        await service.CreateAsync("merchant-1", "key-1", Request);
        clock.Advance(TimeSpan.FromHours(25)); // the cache entry may still exist; the store must check
        var later = await service.CreateAsync("merchant-1", "key-1", Request);

        Assert.Equal(CreatePaymentOutcome.Created, later.Outcome);
    }

    [Fact]
    public async Task When_redis_is_down_requests_still_work_from_the_database()
    {
        await using var db = NewDb();
        var service = Payments(db, TimeProvider.System, new BrokenCache());

        var first = await service.CreateAsync("merchant-1", "key-1", Request);
        var retry = await service.CreateAsync("merchant-1", "key-1", Request);

        Assert.Equal(CreatePaymentOutcome.Created, first.Outcome);
        Assert.Equal(CreatePaymentOutcome.Replayed, retry.Outcome);
        Assert.Equal(first.Payment!.Id, retry.Payment!.Id);
    }

    [Fact]
    public void Cache_keys_cannot_collide_through_separators()
    {
        Assert.NotEqual(
            IdempotencyStore.CacheKey("payment", "a:b", "c"),
            IdempotencyStore.CacheKey("payment", "a", "b:c"));
    }

    /// <summary>Behaves like an unreachable Redis: every call throws.</summary>
    private sealed class BrokenCache : IDistributedCache
    {
        private static Exception Down() => new InvalidOperationException("Redis is down");

        public byte[]? Get(string key) => throw Down();
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => throw Down();
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw Down();
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => throw Down();
        public void Refresh(string key) => throw Down();
        public Task RefreshAsync(string key, CancellationToken token = default) => throw Down();
        public void Remove(string key) => throw Down();
        public Task RemoveAsync(string key, CancellationToken token = default) => throw Down();
    }
}

public sealed class IdempotencyCleanupTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public IdempotencyCleanupTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task Cleanup_deletes_only_expired_keys()
    {
        var clock = new FakeTimeProvider();
        await using var db = new PaymentsDbContext(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseSqlite(_connection).Options);
        await db.Database.EnsureCreatedAsync();

        var store = new IdempotencyStore(db, clock,
            Options.Create(new IdempotencyOptions { KeyLifetime = TimeSpan.FromHours(24) }));
        store.Add(IdempotencyScope.Payment, "merchant-1", "old", "h", Guid.NewGuid());
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromHours(12));
        store.Add(IdempotencyScope.Payment, "merchant-1", "recent", "h", Guid.NewGuid());
        await db.SaveChangesAsync();

        clock.Advance(TimeSpan.FromHours(13)); // "old" is now 25 h old, "recent" 13 h
        var deleted = await store.DeleteExpiredAsync(default);

        Assert.Equal(1, deleted);
        Assert.Equal("recent", (await db.IdempotencyRecords.AsNoTracking().SingleAsync()).Key);
    }
}
