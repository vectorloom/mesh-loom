using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yarp.ReverseProxy;

namespace Gateway;

/// <summary>
/// /health/ready: the gateway is ready when Orders.Api answers its own /health, at the address the
/// proxy forwards to (the orders-api cluster's destinations, from configuration). Health requests are
/// not traced, here as everywhere (BuildingBlocks.Observability filters /health on both sides).
/// </summary>
public sealed class OrdersApiReadinessCheck(IProxyStateLookup proxyState, IHttpClientFactory httpClientFactory) : IHealthCheck
{
    public const string ClusterId = "orders-api";

    public const string HttpClientName = "orders-api-health";

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!proxyState.TryGetCluster(ClusterId, out var cluster) || cluster.Destinations.IsEmpty)
        {
            return HealthCheckResult.Unhealthy($"No destination is configured for the {ClusterId} cluster.");
        }

        var client = httpClientFactory.CreateClient(HttpClientName);
        foreach (var destination in cluster.Destinations.Values)
        {
            try
            {
                using var response = await client.GetAsync(new Uri(new Uri(destination.Model.Config.Address.TrimEnd('/') + "/"), "health"), cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return HealthCheckResult.Healthy();
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                // Try the next destination; unhealthy if none answers.
            }
        }

        return HealthCheckResult.Unhealthy("Orders.Api is not reachable.");
    }
}
