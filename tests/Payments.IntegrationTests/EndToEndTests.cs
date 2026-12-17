using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Payments.Core.Domain;
using Payments.Core.Services;
using Payments.Worker;
using Xunit;

namespace Payments.IntegrationTests;

[Collection(PaymentsStackCollection.Name)]
public class EndToEndTests
{
    // The worker handles messages one at a time; leave room for messages queued by other tests.
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(90);

    private readonly PaymentsStackFixture _stack;

    public EndToEndTests(PaymentsStackFixture stack) => _stack = stack;

    [Fact]
    public async Task Payment_goes_from_the_api_through_the_outbox_and_rabbitmq_to_the_worker()
    {
        var client = _stack.Api.CreateClient();
        var merchant = "m-" + Guid.NewGuid().ToString("N")[..8];
        const string correlationId = "it-e2e-1";

        using var response = await client.SendAsync(
            ApiClient.CreatePayment(merchant, "key-1", correlationId: correlationId));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(correlationId, response.Headers.GetValues("X-Correlation-Id").Single());
        var created = (await response.Content.ReadFromJsonAsync<PaymentDto>())!;
        Assert.Equal("Pending", created.Status);

        var authorized = await ApiClient.WaitForStatusAsync(client, merchant, created.Id, "Authorized", WorkerTimeout);
        Assert.Equal(created.Id, authorized.Id);

        // The event was published once, carried the request's correlation id, and was processed once.
        await using var db = _stack.CreateDbContext();
        var outbox = await db.OutboxMessages
            .Where(m => m.Payload.Contains(created.Id.ToString()))
            .ToListAsync();
        var message = Assert.Single(outbox);
        Assert.NotNull(message.PublishedAt);
        Assert.Equal(correlationId, message.CorrelationId);

        var processed = await db.ProcessedMessages
            .CountAsync(p => p.MessageId == message.Id && p.Consumer == PaymentAuthorizationHandler.ConsumerName);
        Assert.Equal(1, processed);
    }

    [Fact]
    public async Task Amount_above_the_bank_limit_is_declined_by_the_worker()
    {
        var client = _stack.Api.CreateClient();
        var merchant = "m-" + Guid.NewGuid().ToString("N")[..8];

        using var response = await client.SendAsync(ApiClient.CreatePayment(merchant, "key-big", amount: 20_000m));
        var created = (await response.Content.ReadFromJsonAsync<PaymentDto>())!;

        var declined = await ApiClient.WaitForStatusAsync(client, merchant, created.Id, "Declined", WorkerTimeout);
        Assert.Equal("Declined", declined.Status);
    }

    [Fact]
    public async Task Retrying_a_request_returns_the_same_payment()
    {
        var client = _stack.Api.CreateClient();
        var merchant = "m-" + Guid.NewGuid().ToString("N")[..8];

        using var first = await client.SendAsync(ApiClient.CreatePayment(merchant, "key-retry"));
        using var retry = await client.SendAsync(ApiClient.CreatePayment(merchant, "key-retry"));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("true", retry.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(
            (await first.Content.ReadFromJsonAsync<PaymentDto>())!.Id,
            (await retry.Content.ReadFromJsonAsync<PaymentDto>())!.Id);
    }

    [Fact]
    public async Task Reusing_a_key_with_a_different_body_is_rejected()
    {
        var client = _stack.Api.CreateClient();
        var merchant = "m-" + Guid.NewGuid().ToString("N")[..8];

        using var first = await client.SendAsync(ApiClient.CreatePayment(merchant, "key-reuse", amount: 10m));
        using var misuse = await client.SendAsync(ApiClient.CreatePayment(merchant, "key-reuse", amount: 99m));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, misuse.StatusCode);
    }

    [Fact]
    public async Task Readiness_check_is_healthy_against_real_sql_server_and_rabbitmq()
    {
        var client = _stack.Api.CreateClient();

        using var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var checks = body.RootElement.GetProperty("checks");
        Assert.Equal("Healthy", checks.GetProperty("sqlserver").GetProperty("status").GetString());
        Assert.Equal("Healthy", checks.GetProperty("rabbitmq").GetProperty("status").GetString());
        Assert.Equal("Healthy", checks.GetProperty("redis").GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_new_payment_key_is_stored_in_redis()
    {
        var client = _stack.Api.CreateClient();
        var merchant = "m-" + Guid.NewGuid().ToString("N")[..8];

        using var response = await client.SendAsync(ApiClient.CreatePayment(merchant, "key-cached"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var cache = _stack.Api.Services.GetRequiredService<IDistributedCache>();
        var cached = await cache.GetStringAsync(
            IdempotencyStore.CacheKey(IdempotencyScope.Payment, merchant, "key-cached"));
        Assert.NotNull(cached);
    }
}
