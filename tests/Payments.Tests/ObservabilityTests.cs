using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Payments.Api.Observability;
using Payments.Core.Data;
using Payments.Core.Messaging;
using Payments.Core.Observability;
using Payments.Core.Services;
using Xunit;

namespace Payments.Tests;

public class ObservabilityTests
{
    [Theory]
    [InlineData("order-42")]
    [InlineData("4b3e0c1d9f2a4e6b8c7d5e3f1a2b4c6d")]
    [InlineData("  trace_1.2  ")]
    public void A_safe_incoming_correlation_id_is_kept(string incoming)
    {
        Assert.Equal(incoming.Trim(), CorrelationContext.Normalize(incoming));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("has spaces inside")]
    [InlineData("line\nbreak")] // log injection attempt
    [InlineData("<script>")]
    public void A_missing_or_unsafe_correlation_id_is_replaced(string? incoming)
    {
        var id = CorrelationContext.Normalize(incoming);

        Assert.NotEqual(incoming, id);
        Assert.Equal(32, id.Length); // a new Guid in "N" format
    }

    [Fact]
    public void An_overlong_correlation_id_is_replaced()
    {
        var tooLong = new string('a', CorrelationContext.MaxLength + 1);

        Assert.NotEqual(tooLong, CorrelationContext.Normalize(tooLong));
    }

    [Fact]
    public async Task Middleware_echoes_the_id_and_exposes_it_to_the_request()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[CorrelationContext.HeaderName] = "req-123";
        string? seenInsideRequest = null;

        var middleware = new CorrelationIdMiddleware(_ =>
        {
            seenInsideRequest = CorrelationContext.Current;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.Equal("req-123", seenInsideRequest);
        Assert.Equal("req-123", context.Response.Headers[CorrelationContext.HeaderName].ToString());
    }

    [Fact]
    public async Task Middleware_creates_an_id_when_the_client_sends_none()
    {
        var context = new DefaultHttpContext();
        var middleware = new CorrelationIdMiddleware(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context);

        Assert.False(string.IsNullOrEmpty(context.Response.Headers[CorrelationContext.HeaderName].ToString()));
    }

    [Fact]
    public async Task Outbox_message_carries_the_request_correlation_id()
    {
        await using var db = new PaymentsDbContext(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        var service = new PaymentService(db, TimeProvider.System);

        CorrelationContext.Current = "req-abc";
        await service.CreateAsync("merchant-1", "key-1", new CreatePaymentRequest(10m, "EUR", "tok"));

        var message = await db.OutboxMessages.SingleAsync();
        Assert.Equal("req-abc", message.CorrelationId);
    }

    [Fact]
    public async Task RabbitMq_health_check_reports_unhealthy_when_the_broker_is_unreachable()
    {
        // Port 1 on localhost: nothing listens there, the connection is refused immediately.
        var options = Options.Create(new RabbitMqOptions { HostName = "localhost", Port = 1 });
        var check = new RabbitMqHealthCheck(options);
        var context = new HealthCheckContext
        {
            Registration = new HealthCheckRegistration("rabbitmq", check, HealthStatus.Unhealthy, tags: null)
        };

        var result = await check.CheckHealthAsync(context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.NotNull(result.Exception);
    }
}
