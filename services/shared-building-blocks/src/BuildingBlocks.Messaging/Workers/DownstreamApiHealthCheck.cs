using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BuildingBlocks.Messaging.Workers;

/// <summary>
/// Readiness: can this worker reach a downstream API it depends on? Calls the API's liveness
/// endpoint (/health, anonymous) with a plain short-timeout client. That's deliberately not the
/// typed clients' retry/circuit-breaker pipeline, so a probe neither waits on retries nor trips
/// the breaker. Liveness rather than the API's own /health/ready, so one dependency's database
/// blip doesn't cascade into every caller being marked unready.
/// </summary>
public sealed class DownstreamApiHealthCheck(IHttpClientFactory httpClientFactory, Uri healthUri) : IHealthCheck
{
    public const string HttpClientName = "downstream-health";

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClientFactory.CreateClient(HttpClientName).GetAsync(healthUri, cancellationToken);
            return response.IsSuccessStatusCode
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy($"{healthUri} returned {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return HealthCheckResult.Unhealthy($"{healthUri} is not reachable.", ex);
        }
    }
}
