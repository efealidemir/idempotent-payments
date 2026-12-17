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

builder.Services.AddPaymentsWorker(builder.Configuration);

builder.Build().Run();
