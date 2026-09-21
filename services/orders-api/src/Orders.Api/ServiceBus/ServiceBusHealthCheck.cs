using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Orders.Api.ServiceBus;

/// <summary>
/// Readiness actually checks Service Bus connectivity, not just that the process is up -- per
/// docs/coding-standards.md ("/health/ready ... actually checks its DB and Service Bus
/// connectivity"). Opens an AMQP sender link to the order-placed-trigger queue: the emulator's
/// HTTP port (5300) does not implement the management API (every path answers with the same
/// Atom "Publicly Listed Services" feed) and its AMQP endpoint has no $management node, so
/// neither ServiceBusAdministrationClient nor PeekMessage can be used. CreateMessageBatchAsync
/// forces the link open without sending or locking anything, which proves the connection works
/// and the Config.json queue exists.
/// </summary>
public class ServiceBusHealthCheck(ServiceBusClient client) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var sender = client.CreateSender("order-placed-trigger");
            using var batch = await sender.CreateMessageBatchAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Service Bus emulator is not reachable.", ex);
        }
    }
}
