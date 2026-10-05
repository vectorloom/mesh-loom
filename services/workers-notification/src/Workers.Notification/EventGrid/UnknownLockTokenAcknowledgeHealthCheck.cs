using Azure.Messaging.EventGrid.Namespaces;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Workers.Notification.EventGrid;

/// <summary>
/// Readiness: <b>acknowledges a lock token that can't exist</b> ("readiness-probe") on the
/// notifications subscription, and reports Healthy if Event Grid answers.
/// <para>
/// Why this odd call: it is the cheapest one that reaches the subscription and can't change
/// anything. Event Grid's data plane (EventGridReceiverClient in Azure.Messaging.EventGrid.Namespaces
/// 1.1.0) offers only receive, acknowledge, release, reject and renew-locks; there is no
/// side-effect-free "get subscription". A receive can take (lock) a real event and waits up to
/// 50 s when there is none. Release and reject would act on a real token. Renew-locks would be
/// the gentlest, but the emulator doesn't implement it (404, checked in Milestone 6). An
/// acknowledge of a token no event can have settles nothing: both the emulator and Azure answer
/// 200 and list the token under failedLockTokens.
/// </para>
/// <para>
/// What it proves: the endpoint answers and accepts the credential (a bad key, or in Azure a
/// missing topic or subscription, is a 401/403/404 and Unhealthy). Locally it proves less: the
/// emulator answers 200 even for a topic or subscription that doesn't exist (docs/architecture.md
/// section 2d). Its result is also a health metric, like every check (HealthCheckTelemetryPublisher).
/// </para>
/// </summary>
public sealed class UnknownLockTokenAcknowledgeHealthCheck(EventGridReceiverClient client) : IHealthCheck
{
    public const string Name = "eventgrid-notifications";

    public const string ProbeLockToken = "readiness-probe";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            await client.AcknowledgeAsync([ProbeLockToken], timeout.Token);
            return HealthCheckResult.Healthy("Event Grid answered an acknowledge of the probe lock token.");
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
