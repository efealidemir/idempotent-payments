using Microsoft.EntityFrameworkCore;
using Payments.Core.Data;
using Payments.Core.Messaging;
using Payments.Worker;
using Serilog;
using Serilog.Formatting.Compact;

var builder = Host.CreateApplicationBuilder(args);

// Same JSON log format as the API, so both services can be searched by CorrelationId together.
builder.Services.AddSerilog((services, logger) => logger
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "payments-worker")
    .WriteTo.Console(new CompactJsonFormatter()));

builder.Services.AddDbContext<PaymentsDbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Payments")));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection("RabbitMq"));
builder.Services.AddSingleton<IBankAuthorizer, FakeBankAuthorizer>();
builder.Services.AddScoped<PaymentAuthorizationHandler>();
builder.Services.AddHostedService<PaymentCreatedConsumer>();

builder.Build().Run();
