using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Gateway;

/// <summary>One fixed-window limit: <see cref="PermitLimit"/> requests per <see cref="Window"/>.</summary>
public sealed class RateLimit
{
    public int PermitLimit { get; set; }

    public TimeSpan Window { get; set; }
}

/// <summary>Gateway:RateLimiting (appsettings.json; compose can override each value).</summary>
public sealed class EdgeRateLimitOptions
{
    public const string SectionName = "Gateway:RateLimiting";

    /// <summary>Every partner client's limit unless <see cref="Clients"/> names it.</summary>
    public RateLimit PerClient { get; set; } = new() { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) };

    /// <summary>Per-client overrides, by client id. storefront-web gets far more than a partner: it
    /// carries every Storefront customer.</summary>
    public Dictionary<string, RateLimit> Clients { get; set; } = new(StringComparer.Ordinal);

    /// <summary>POST /connect/token, per client IP: anonymous by nature (it is where a client
    /// proves who it is), so stricter than the API routes.</summary>
    public RateLimit TokenPerIp { get; set; } = new() { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) };

    public RateLimit ForClient(string clientId) => Clients.TryGetValue(clientId, out var limit) ? limit : PerClient;
}

/// <summary>
/// Rate limiting at the edge (Milestone 7), the analog of APIM's rate-limit-by-key. The API routes
/// are partitioned by the VALIDATED client_id claim (authentication runs first, so a caller can't
/// pick its partition by sending a header), so one partner hitting its limit never throttles another
/// partner or the Storefront. POST /connect/token is partitioned by the connection's IP: the gateway
/// is the public edge, so it does not trust X-Forwarded-For from callers. A rejection is a 429
/// ProblemDetails with Retry-After.
/// <para>
/// The counters are in memory, per gateway instance: two instances would each allow the full limit.
/// In Azure, APIM's rate-limit-by-key (or a distributed limiter behind more than one YARP instance)
/// is what makes a limit global.
/// </para>
/// </summary>
public static class EdgeRateLimiting
{
    public const string PerClientPolicy = "per-client";

    public const string TokenPerIpPolicy = "token-per-ip";

    public static IServiceCollection AddEdgeRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<EdgeRateLimitOptions>(configuration.GetSection(EdgeRateLimitOptions.SectionName));

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            // A partition's limit is read when the partition is first used (the limiter is created
            // then), so a configuration change applies to clients the instance hasn't seen yet.
            options.AddPolicy(PerClientPolicy, context =>
            {
                var clientId = context.User.FindFirst(EdgeAuthentication.ClientIdClaim)?.Value ?? "(none)";
                var limit = Options(context).ForClient(clientId);
                return RateLimitPartition.GetFixedWindowLimiter($"client:{clientId}", _ => FixedWindow(limit));
            });

            options.AddPolicy(TokenPerIpPolicy, context =>
            {
                var ip = context.Connection.RemoteIpAddress?.ToString() ?? "(unknown)";
                var limit = Options(context).TokenPerIp;
                return RateLimitPartition.GetFixedWindowLimiter($"ip:{ip}", _ => FixedWindow(limit));
            });

            options.OnRejected = async (rejected, cancellationToken) =>
            {
                var retryAfter = rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait)
                    ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))
                    : 1;
                rejected.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
                await GatewayProblems.WriteAsync(
                    rejected.HttpContext,
                    StatusCodes.Status429TooManyRequests,
                    "Too many requests.",
                    $"This client's request limit was reached. Retry after {retryAfter} s.");
            };
        });

        return services;
    }

    private static EdgeRateLimitOptions Options(HttpContext context) =>
        context.RequestServices.GetRequiredService<IOptionsMonitor<EdgeRateLimitOptions>>().CurrentValue;

    private static FixedWindowRateLimiterOptions FixedWindow(RateLimit limit) => new()
    {
        PermitLimit = Math.Max(1, limit.PermitLimit),
        Window = limit.Window > TimeSpan.Zero ? limit.Window : TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true,
    };
}
