using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Orders.Api.ServiceBus;

/// <summary>
/// Readiness actually checks Service Bus connectivity, not just that the process is up -- per
/// docs/coding-standards.md ("/health/ready ... actually checks its DB and Service Bus
/// connectivity"). Confirms the order-placed-trigger queue is reachable via the same
/// management-plane client MassTransit uses to verify Config.json's pre-provisioned queues.
/// </summary>
public class ServiceBusHealthCheck(ServiceBusAdministrationClient adminClient) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await adminClient.GetQueueAsync("order-placed-trigger", cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Service Bus emulator is not reachable.", ex);
        }
    }
}
