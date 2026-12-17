using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Payments.Core.Data;
using Payments.Core.Domain;

namespace Payments.Core.Services;

public class IdempotencyOptions
{
    /// <summary>How long a key protects against duplicates. Stripe uses 24 hours.</summary>
    public TimeSpan KeyLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How often expired keys are deleted from the database.</summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// Looks up idempotency keys: Redis first (a fast answer for retries), SQL Server as the source of truth.
/// Redis is only a cache. If it is down or slow, lookups fall back to the database and nothing breaks;
/// uniqueness is always enforced by the database's unique index, never by the cache.
/// </summary>
public class IdempotencyStore
{
    private readonly PaymentsDbContext _db;
    private readonly TimeProvider _clock;
    private readonly IdempotencyOptions _options;
    private readonly IDistributedCache? _cache;
    private readonly ILogger<IdempotencyStore> _logger;

    public IdempotencyStore(
        PaymentsDbContext db,
        TimeProvider clock,
        IOptions<IdempotencyOptions>? options = null,
        IDistributedCache? cache = null,
        ILogger<IdempotencyStore>? logger = null)
    {
        _db = db;
        _clock = clock;
        _options = options?.Value ?? new IdempotencyOptions();
        _cache = cache;
        _logger = logger ?? NullLogger<IdempotencyStore>.Instance;
    }

    /// <summary>The key's live record, or null if the key is unknown or has expired.</summary>
    public async Task<IdempotencyRecord?> FindAsync(string scope, string merchantId, string key, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();

        var cached = await GetCachedAsync(scope, merchantId, key, ct);
        if (cached is not null && !cached.IsExpired(now))
            return cached;

        var record = await _db.IdempotencyRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Scope == scope && r.MerchantId == merchantId && r.Key == key, ct);
        if (record is null)
            return null;

        if (record.IsExpired(now))
        {
            await DeleteAsync(record, ct); // free the key so a new request can use it
            return null;
        }

        await CacheAsync(record, ct);
        return record;
    }

    /// <summary>Adds the record to the current unit of work: it commits with the payment or refund.</summary>
    public IdempotencyRecord Add(string scope, string merchantId, string key, string requestHash, Guid resourceId)
    {
        var now = _clock.GetUtcNow();
        var record = new IdempotencyRecord
        {
            Scope = scope,
            MerchantId = merchantId,
            Key = key,
            RequestHash = requestHash,
            ResourceId = resourceId,
            CreatedAt = now,
            ExpiresAtUtc = (now + _options.KeyLifetime).UtcDateTime
        };
        _db.IdempotencyRecords.Add(record);
        return record;
    }

    /// <summary>Puts a committed record in Redis until it expires. Never fails the request.</summary>
    public async Task CacheAsync(IdempotencyRecord record, CancellationToken ct)
    {
        if (_cache is null) return;

        var timeLeft = record.ExpiresAtUtc - _clock.GetUtcNow().UtcDateTime;
        if (timeLeft <= TimeSpan.Zero) return;

        try
        {
            await _cache.SetStringAsync(CacheKey(record.Scope, record.MerchantId, record.Key),
                JsonSerializer.Serialize(record),
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = timeLeft }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Idempotency cache unavailable; continuing without it");
        }
    }

    /// <summary>Deletes every expired record. Run periodically by IdempotencyKeyCleanupService.</summary>
    public Task<int> DeleteExpiredAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return _db.IdempotencyRecords.Where(r => r.ExpiresAtUtc <= now).ExecuteDeleteAsync(ct);
    }

    /// <summary>Hashed so merchant ids or keys containing ':' cannot collide with each other.</summary>
    public static string CacheKey(string scope, string merchantId, string key) =>
        "idem:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope}\n{merchantId}\n{key}")));

    private async Task<IdempotencyRecord?> GetCachedAsync(string scope, string merchantId, string key, CancellationToken ct)
    {
        if (_cache is null) return null;

        try
        {
            var json = await _cache.GetStringAsync(CacheKey(scope, merchantId, key), ct);
            return json is null ? null : JsonSerializer.Deserialize<IdempotencyRecord>(json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Idempotency cache unavailable; reading from the database");
            return null;
        }
    }

    private async Task DeleteAsync(IdempotencyRecord record, CancellationToken ct)
    {
        // Lookups run before the caller adds anything, so starting from an empty change tracker is safe
        // and avoids a clash with a tracked copy of the same record.
        _db.ChangeTracker.Clear();
        _db.IdempotencyRecords.Remove(record);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request (or the cleanup job) deleted it first: same result.
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }

        if (_cache is not null)
        {
            try { await _cache.RemoveAsync(CacheKey(record.Scope, record.MerchantId, record.Key), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not remove an expired key from the idempotency cache");
            }
        }
    }
}
