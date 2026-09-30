using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BuildingBlocks.Messaging;

/// <summary>
/// Readiness actually checks Service Bus connectivity, not just that the process is up -- per
/// docs/coding-standards.md ("/health/ready ... actually checks its DB and Service Bus
/// connectivity"). Opens an AMQP sender link to the given queue: the emulator's HTTP port (5300)
/// does not implement the management API (every path answers with the same Atom "Publicly
/// Listed Services" feed) and its AMQP endpoint has no $management node, so neither
/// ServiceBusAdministrationClient nor PeekMessage can be used. CreateMessageBatchAsync forces the
/// link open without sending or locking anything, which proves the connection works and the
/// Config.json queue exists.
/// </summary>
public class ServiceBusHealthCheck(ServiceBusClient client, string queueName) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var sender = client.CreateSender(queueName);
            using var batch = await sender.CreateMessageBatchAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Service Bus emulator is not reachable.", ex);
        }
    }
}

public static class ServiceBusHealthCheckBuilderExtensions
{
    /// <summary>Adds a <see cref="ServiceBusHealthCheck"/> that probes <paramref name="queueName"/>,
    /// normally the queue the calling service sends to or consumes from.</summary>
    public static IHealthChecksBuilder AddServiceBusQueueCheck(
        this IHealthChecksBuilder builder,
        string queueName,
        string name = "service-bus",
        IEnumerable<string>? tags = null) =>
        builder.Add(new HealthCheckRegistration(
            name,
            sp => new ServiceBusHealthCheck(sp.GetRequiredService<ServiceBusClient>(), queueName),
            failureStatus: null,
            tags));
}
