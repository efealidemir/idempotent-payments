using Microsoft.Extensions.Options;
using Payments.Core.Services;

namespace Payments.Api;

/// <summary>Deletes expired idempotency keys every few minutes so the table stays small.</summary>
public class IdempotencyKeyCleanupService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IdempotencyOptions _options;
    private readonly ILogger<IdempotencyKeyCleanupService> _logger;

    public IdempotencyKeyCleanupService(IServiceScopeFactory scopes, IOptions<IdempotencyOptions> options,
        ILogger<IdempotencyKeyCleanupService> logger)
    {
        _scopes = scopes;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.CleanupInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var deleted = await scope.ServiceProvider.GetRequiredService<IdempotencyStore>()
                    .DeleteExpiredAsync(stoppingToken);
                if (deleted > 0)
                    _logger.LogInformation("Deleted {Count} expired idempotency keys", deleted);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Idempotency key cleanup failed; will retry");
            }
        }
    }
}
