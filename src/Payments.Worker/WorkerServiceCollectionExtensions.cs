using Microsoft.EntityFrameworkCore;
using Payments.Core.Data;
using Payments.Core.Messaging;

namespace Payments.Worker;

public static class WorkerServiceCollectionExtensions
{
    /// <summary>
    /// Everything the worker needs, in one place, so Program.cs and the integration tests
    /// run exactly the same registrations.
    /// </summary>
    public static IServiceCollection AddPaymentsWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<PaymentsDbContext>(o =>
            o.UseSqlServer(configuration.GetConnectionString("Payments")));
        services.AddSingleton(TimeProvider.System);
        services.Configure<RabbitMqOptions>(configuration.GetSection("RabbitMq"));
        services.AddSingleton<IBankAuthorizer, FakeBankAuthorizer>();
        services.AddScoped<PaymentAuthorizationHandler>();
        services.AddSingleton<IBankRefunder, FakeBankRefunder>();
        services.AddScoped<RefundHandler>();
        services.AddHostedService<PaymentEventsConsumer>();
        return services;
    }
}
