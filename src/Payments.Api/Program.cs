using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Payments.Api;
using Payments.Api.Endpoints;
using Payments.Api.Observability;
using Payments.Core.Data;
using Payments.Core.Messaging;
using Payments.Core.Services;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

// Structured JSON logs on stdout: one event per line, ready for Seq / Elastic / Datadog.
builder.Host.UseSerilog((context, services, logger) => logger
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "payments-api")
    .WriteTo.Console(new CompactJsonFormatter()));

builder.Services.AddDbContext<PaymentsDbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Payments")));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<PaymentService>();
builder.Services.AddScoped<RefundService>();

// Idempotency keys live 24 h by default (section "Idempotency"); expired ones are deleted in the background.
builder.Services.Configure<IdempotencyOptions>(builder.Configuration.GetSection("Idempotency"));
builder.Services.AddScoped<IdempotencyStore>();
builder.Services.AddHostedService<IdempotencyKeyCleanupService>();

// Redis is optional: without "Redis:Configuration" every lookup goes to SQL Server.
var redisConfiguration = builder.Configuration["Redis:Configuration"];
if (!string.IsNullOrWhiteSpace(redisConfiguration))
{
    builder.Services.AddStackExchangeRedisCache(o =>
    {
        o.Configuration = redisConfiguration;
        o.InstanceName = "payments:";
    });
}
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection("RabbitMq"));
builder.Services.AddHostedService<OutboxPublisher>();

var healthChecks = builder.Services.AddHealthChecks()
    .AddDbContextCheck<PaymentsDbContext>("sqlserver", tags: ["ready"])
    .AddCheck<RabbitMqHealthCheck>("rabbitmq", tags: ["ready"]);
if (!string.IsNullOrWhiteSpace(redisConfiguration))
{
    // Degraded, not Unhealthy: the API keeps working from SQL Server when Redis is down,
    // so a Redis outage must not take the instance out of the load balancer.
    healthChecks.AddCheck<RedisHealthCheck>("redis", failureStatus: HealthStatus.Degraded, tags: ["ready"]);
}

var app = builder.Build();

// Demo convenience: create the schema on start-up. Replace with EF migrations (roadmap).
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
    await db.Database.EnsureCreatedAsync();
}

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseSerilogRequestLogging(); // one summary line per request, with the correlation id

app.MapPaymentEndpoints();

// Liveness: the process is up (no dependency checks, so a slow database never restarts the API).
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
// Readiness: SQL Server and RabbitMQ are reachable; a load balancer should only route traffic when this is 200.
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = HealthResponseWriter.WriteAsync
});

app.Run();

public partial class Program; // for WebApplicationFactory in integration tests
