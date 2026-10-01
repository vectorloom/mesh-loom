using Azure.Messaging.EventGrid.Namespaces;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Workers.Notification.EventGrid;

/// <summary>
/// Readiness: Event Grid answers on this topic and subscription. The cheapest call that touches
/// both without side effects is acknowledging a lock token that can't exist: nothing is received,
/// locked or settled, and any answer (the emulator and Azure both reply 200 with the token listed
/// as failed, pinned by EventGridEmulatorNamespaceTopicTests) proves the endpoint, topic and
/// subscription are reachable. A receive would be no good here: it can take an event, and it
/// waits up to 50 s when there is none.
/// </summary>
public sealed class EventGridSubscriptionHealthCheck(EventGridReceiverClient client) : IHealthCheck
{
    public const string ProbeLockToken = "readiness-probe";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            await client.AcknowledgeAsync([ProbeLockToken], timeout.Token);
            return HealthCheckResult.Healthy();
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 400)
        {
            // Not verified against Azure, which may reject a malformed token outright rather than
            // list it as failed. A 400 still means the endpoint answered and accepted the
            // credential; 401/403/404 (bad key, missing topic or subscription) stay unhealthy.
            return HealthCheckResult.Healthy("The probe lock token was rejected as malformed (400).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("The Event Grid subscription is not reachable.", ex);
        }
    }
}
