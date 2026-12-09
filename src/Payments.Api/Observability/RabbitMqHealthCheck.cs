using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Payments.Core.Messaging;

namespace Payments.Api.Observability;

/// <summary>Healthy when a connection to the broker can be opened and the payments queue exists.</summary>
public class RabbitMqHealthCheck : IHealthCheck
{
    private readonly RabbitMqOptions _options;

    public RabbitMqHealthCheck(IOptions<RabbitMqOptions> options) => _options = options.Value;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var connection = RabbitMq.Connect(_options);
            using var channel = connection.CreateModel();
            var queue = channel.QueueDeclarePassive(_options.QueueName);

            return Task.FromResult(HealthCheckResult.Healthy(
                $"Queue '{_options.QueueName}' reachable",
                new Dictionary<string, object> { ["messages"] = queue.MessageCount, ["consumers"] = queue.ConsumerCount }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new HealthCheckResult(context.Registration.FailureStatus,
                "RabbitMQ unreachable or queue missing", ex));
        }
    }
}
