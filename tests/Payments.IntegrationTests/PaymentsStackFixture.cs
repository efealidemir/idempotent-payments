using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Payments.Core.Data;
using Payments.Worker;
using Testcontainers.MsSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;
using Xunit;

namespace Payments.IntegrationTests;

/// <summary>
/// Starts the real dependencies once for all integration tests: SQL Server, RabbitMQ and Redis in Docker
/// (Testcontainers), the API in-process (WebApplicationFactory) and the worker as a hosted service.
/// Nothing is mocked: the unique index, the outbox, the broker and the consumer are the real ones.
/// </summary>
public sealed class PaymentsStackFixture : IAsyncLifetime
{
    private const string RabbitUser = "payments";
    private const string RabbitPassword = "payments";

    private readonly MsSqlContainer _sql = new MsSqlBuilder().Build();

    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder()
        .WithUsername(RabbitUser)
        .WithPassword(RabbitPassword)
        .Build();

    private readonly RedisContainer _redis = new RedisBuilder().Build();

    private IHost? _worker;

    public WebApplicationFactory<Program> Api { get; private set; } = default!;
    public string ConnectionString { get; private set; } = default!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_sql.StartAsync(), _rabbit.StartAsync(), _redis.StartAsync());

        ConnectionString = new SqlConnectionStringBuilder(_sql.GetConnectionString())
        {
            InitialCatalog = "Payments"
        }.ConnectionString;

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Payments"] = ConnectionString,
            ["RabbitMq:HostName"] = _rabbit.Hostname,
            ["RabbitMq:Port"] = _rabbit.GetMappedPublicPort(RabbitMqBuilder.RabbitMqPort).ToString(),
            ["RabbitMq:UserName"] = RabbitUser,
            ["RabbitMq:Password"] = RabbitPassword,
            ["RabbitMq:QueueName"] = "payments.events",
            ["Redis:Configuration"] = _redis.GetConnectionString()
        };

        Api = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings)
                builder.UseSetting(key, value);
        });

        // Creating a client starts the API, which creates the database schema.
        using (var _ = Api.CreateClient()) { }

        var workerBuilder = Host.CreateApplicationBuilder();
        workerBuilder.Configuration.AddInMemoryCollection(settings);
        workerBuilder.Services.AddPaymentsWorker(workerBuilder.Configuration);
        _worker = workerBuilder.Build();
        await _worker.StartAsync();
    }

    public PaymentsDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseSqlServer(ConnectionString).Options);

    public async Task DisposeAsync()
    {
        if (_worker is not null)
        {
            await _worker.StopAsync();
            _worker.Dispose();
        }

        if (Api is not null)
            await Api.DisposeAsync();

        await _redis.DisposeAsync();
        await _rabbit.DisposeAsync();
        await _sql.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class PaymentsStackCollection : ICollectionFixture<PaymentsStackFixture>
{
    public const string Name = "payments stack";
}
