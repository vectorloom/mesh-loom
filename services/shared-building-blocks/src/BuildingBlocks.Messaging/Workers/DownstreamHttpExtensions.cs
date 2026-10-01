using BuildingBlocks.ServiceAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BuildingBlocks.Messaging.Workers;

public static class DownstreamHttpExtensions
{
    public const string ResilienceSectionKey = "DownstreamHttp:Resilience";

    /// <summary>
    /// A typed HttpClient for an internal API, with its base URL from configuration key
    /// <paramref name="baseUrlKey"/>. It stamps X-Internal-Api-Key (InternalAuth:ApiKey) on every
    /// attempt and runs Microsoft.Extensions.Http.Resilience's standard pipeline (rate limiter,
    /// total timeout, retry, circuit breaker, per-attempt timeout). Its timeouts, retry and
    /// breaker settings come from DownstreamHttp:Resilience, set explicitly in each worker's
    /// appsettings.json rather than left at library defaults. The base URL is read when a client
    /// is created, so test configuration overrides apply.
    /// </summary>
    public static IHttpClientBuilder AddDownstreamApiClient<TClient>(
        this IServiceCollection services,
        string baseUrlKey,
        IConfiguration configuration)
        where TClient : class
    {
        var client = services.AddHttpClient<TClient>((sp, http) => http.BaseAddress = BaseUri(sp, baseUrlKey));

        // Handler order = registration order, outermost first: the resilience pipeline wraps the
        // key handler, so every retry attempt is a fresh request that gets the header stamped
        // again.
        client.AddStandardResilienceHandler(configuration.GetSection(ResilienceSectionKey));
        client.AddInternalApiKeyHandler();

        services.AddHttpClient(DownstreamApiHealthCheck.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(5));
        return client;
    }

    /// <summary>A readiness check against the /health liveness endpoint of the API whose base URL
    /// is at <paramref name="baseUrlKey"/>.</summary>
    public static IHealthChecksBuilder AddDownstreamApiCheck(
        this IHealthChecksBuilder builder,
        string name,
        string baseUrlKey,
        IEnumerable<string> tags) =>
        builder.Add(new HealthCheckRegistration(
            name,
            sp => new DownstreamApiHealthCheck(
                sp.GetRequiredService<IHttpClientFactory>(),
                new Uri(BaseUri(sp, baseUrlKey), "health")),
            failureStatus: null,
            tags));

    private static Uri BaseUri(IServiceProvider sp, string key)
    {
        var value = sp.GetRequiredService<IConfiguration>()[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{key} is not configured.");
        }

        // A trailing slash makes the clients' relative paths ("v1/...") resolve under it.
        return new Uri(value.TrimEnd('/') + "/");
    }
}
