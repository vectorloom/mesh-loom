using System.Net;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace OrderFulfillment.Orchestrator.Functions;

/// <summary>
/// /health (liveness: the worker process answers) and /health/ready (checks tagged "ready"), the
/// same pair every service exposes (docs/coding-standards.md), for the compose healthcheck.
/// host.json sets an empty HTTP route prefix, so these aren't under /api.
/// </summary>
public sealed class HealthFunctions(HealthCheckService healthChecks)
{
    public const string LiveFunction = "Health";
    public const string ReadyFunction = "HealthReady";

    [Function(LiveFunction)]
    public static HttpResponseData Live(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "health")] HttpRequestData request) =>
        request.CreateResponse(HttpStatusCode.OK);

    [Function(ReadyFunction)]
    public async Task<HttpResponseData> Ready(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "health/ready")] HttpRequestData request,
        CancellationToken cancellationToken)
    {
        var report = await healthChecks.CheckHealthAsync(check => check.Tags.Contains("ready"), cancellationToken);
        var response = request.CreateResponse(report.Status == HealthStatus.Healthy ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
        await response.WriteStringAsync(report.Status.ToString(), cancellationToken);
        return response;
    }
}
