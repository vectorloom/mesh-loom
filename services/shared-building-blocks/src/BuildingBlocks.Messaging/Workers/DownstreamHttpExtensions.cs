using System.Net;
using System.Net.Sockets;
using BuildingBlocks.ServiceAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.Retry;

namespace BuildingBlocks.Messaging.Workers;

public static class DownstreamHttpExtensions
{
    public const string ResilienceSectionKey = "DownstreamHttp:Resilience";

    public const string ConnectTimeoutKey = "DownstreamHttp:ConnectTimeout";

    /// <summary>
    /// Kept below the 5 s per-attempt timeout on purpose: a connect timeout equal to it would never
    /// fire first. With a stopped compose container, the DNS lookup of its name is forwarded to the
    /// host's resolver and takes 2-5 s to fail, so without this bound each attempt ran into the
    /// attempt timeout and the in-process retries stretched to about a minute
    /// (docs/architecture.md section 10).
    /// </summary>
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A typed HttpClient for an internal API, with its base URL from configuration key
    /// <paramref name="baseUrlKey"/>. It stamps X-Internal-Api-Key (InternalAuth:ApiKey) on every
    /// attempt and runs Microsoft.Extensions.Http.Resilience's standard pipeline (rate limiter,
    /// total timeout, retry, circuit breaker, per-attempt timeout). Its timeouts, retry and
    /// breaker settings come from DownstreamHttp:Resilience, set explicitly in each worker's
    /// appsettings.json rather than left at library defaults. Connection establishment (DNS lookup
    /// and TCP connect) has its own, shorter bound, DownstreamHttp:ConnectTimeout (default
    /// <see cref="DefaultConnectTimeout"/>), so an unreachable host fails fast instead of using up
    /// the whole attempt timeout. The base URL and connect timeout are read when a client is
    /// created, so test configuration overrides apply.
    /// </summary>
    /// <param name="configure">Optional (Milestone 5): see <see cref="DownstreamApiClientOptions"/>.
    /// The defaults are what every worker uses.</param>
    public static IHttpClientBuilder AddDownstreamApiClient<TClient>(
        this IServiceCollection services,
        string baseUrlKey,
        IConfiguration configuration,
        Action<DownstreamApiClientOptions>? configure = null)
        where TClient : class
    {
        var options = new DownstreamApiClientOptions();
        configure?.Invoke(options);

        var client = services.AddHttpClient<TClient>((sp, http) => http.BaseAddress = BaseUri(sp, baseUrlKey));

        // Handler order = registration order, outermost first: the resilience pipeline wraps the
        // key handler, so every retry attempt is a fresh request that gets the header stamped
        // again.
        var resilience = client.AddStandardResilienceHandler(configuration.GetSection(ResilienceSectionKey));
        if (options.ResilienceOverridesKey is { } overridesKey)
        {
            // Bound after the shared section, so only what the client's own section sets differs.
            resilience.Configure(configuration.GetSection(overridesKey));
        }

        if (options.MaxRetryAfter is { } maxRetryAfter)
        {
            resilience.Configure(pipeline => pipeline.Retry.ShouldHandle = RetryAfterWithin(pipeline.Retry.ShouldHandle, maxRetryAfter));
        }

        if (!options.RetryUnsafeMethods)
        {
            resilience.Configure(pipeline => pipeline.Retry.DisableForUnsafeHttpMethods());
        }

        if (options.SendInternalApiKey)
        {
            client.AddInternalApiKeyHandler();
        }

        client.ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
        {
            ConnectTimeout = ConnectTimeout(sp.GetRequiredService<IConfiguration>()),
            ConnectCallback = ConnectAbandoningSlowLookupsAsync,
        });

        services.AddHttpClient(DownstreamApiHealthCheck.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(5));
        return client;
    }

    /// <summary>A readiness check against the API whose base URL is at <paramref name="baseUrlKey"/>:
    /// its /health liveness endpoint by default, or <paramref name="healthPath"/> (relative to the
    /// base URL). Milestone 7: the Storefront passes "health/ready" for the gateway, whose readiness
    /// is Orders.Api's reachability; its liveness would say nothing about Orders.Api.</summary>
    public static IHealthChecksBuilder AddDownstreamApiCheck(
        this IHealthChecksBuilder builder,
        string name,
        string baseUrlKey,
        IEnumerable<string> tags,
        string healthPath = "health") =>
        builder.Add(new HealthCheckRegistration(
            name,
            sp => new DownstreamApiHealthCheck(
                sp.GetRequiredService<IHttpClientFactory>(),
                new Uri(BaseUri(sp, baseUrlKey), healthPath)),
            failureStatus: null,
            tags));

    /// <summary>
    /// The retry predicate, except that a 429 whose Retry-After is longer than
    /// <paramref name="maxRetryAfter"/> is not retried. The standard pipeline already waits for
    /// Retry-After before retrying a 429; a wait longer than the caller's own time budget would only
    /// end in its total timeout, so the 429 is returned straight away for the caller to report.
    /// </summary>
    public static Func<RetryPredicateArguments<HttpResponseMessage>, ValueTask<bool>> RetryAfterWithin(
        Func<RetryPredicateArguments<HttpResponseMessage>, ValueTask<bool>> inner,
        TimeSpan maxRetryAfter) =>
        args => args.Outcome.Result is { StatusCode: HttpStatusCode.TooManyRequests } response
                && RetryAfter(response) is { } wait
                && wait > maxRetryAfter
            ? ValueTask.FromResult(false)
            : inner(args);

    /// <summary>A response's Retry-After as a delay (either form), or null without one.</summary>
    public static TimeSpan? RetryAfter(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } => date - DateTimeOffset.UtcNow,
        _ => null,
    };

    /// <summary>DownstreamHttp:ConnectTimeout, or <see cref="DefaultConnectTimeout"/> when unset.</summary>
    public static TimeSpan ConnectTimeout(IConfiguration configuration) =>
        configuration.GetValue(ConnectTimeoutKey, DefaultConnectTimeout);

    /// <summary>
    /// The default connect, except that it gives up as soon as the token fires (it carries
    /// ConnectTimeout). By default the handler waits for the DNS lookup to come back before
    /// honoring the timeout, because getaddrinfo can't be cancelled: verified in Milestone 3e,
    /// with a stopped compose container each attempt failed only after 3.9 s with a 2 s
    /// ConnectTimeout. The lookup still finishes in the background; its result is discarded.
    /// </summary>
    private static async ValueTask<Stream> ConnectAbandoningSlowLookupsAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken).AsTask().WaitAsync(cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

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

/// <summary>How <see cref="DownstreamHttpExtensions.AddDownstreamApiClient{TClient}"/> builds a
/// client. Added in Milestone 5 for the Storefront, which calls APIs as a first-party client
/// rather than as a Processing-layer service.</summary>
public sealed class DownstreamApiClientOptions
{
    /// <summary>Stamp X-Internal-Api-Key on every request (default). Only the Processing-layer
    /// workers and the saga hold that key; the Storefront turns it off.</summary>
    public bool SendInternalApiKey { get; set; } = true;

    /// <summary>Retry POST, PUT, PATCH and DELETE too (default). Safe for calls that are idempotent
    /// by OrderId or an Idempotency-Key (the workers' calls, and since Milestone 6b the Storefront's
    /// POST /v1/orders); turn it off for a call that isn't, where a retry could act twice.</summary>
    public bool RetryUnsafeMethods { get; set; } = true;

    /// <summary>Milestone 7: a configuration section bound over DownstreamHttp:Resilience for this
    /// client only (null, the default: none). The Storefront's Orders.Api clients use it for longer
    /// timeouts than its Inventory.Api client, since they go through the gateway.</summary>
    public string? ResilienceOverridesKey { get; set; }

    /// <summary>Milestone 7: retry a 429 only when its Retry-After is at most this long (null, the
    /// default: any Retry-After, which is the standard pipeline's behavior). A longer wait is
    /// returned to the caller as the 429 instead of running into its total timeout.</summary>
    public TimeSpan? MaxRetryAfter { get; set; }
}
