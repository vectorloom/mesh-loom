using BuildingBlocks.ServiceAuth;
using Yarp.ReverseProxy.Transforms;

namespace Gateway;

/// <summary>
/// Transforms on EVERY route, current and future (added in code, not per route in configuration, so
/// a route added later can't forget them). Everything else YARP forwards as is: Authorization (which
/// Orders.Api validates again), Idempotency-Key, Content-Type, Accept, and the body. Trace context is
/// re-injected by YARP from the gateway's own span, so Orders.Api's span is the gateway's child.
/// </summary>
public static class ProxyTransforms
{
    public static IReverseProxyBuilder AddEdgeTransforms(this IReverseProxyBuilder builder) =>
        builder.AddTransforms(context =>
        {
            // The internal key is the workers' credential for /v1/internal. No legitimate public
            // caller sends it, and it must never reach Orders.Api from outside, on any route.
            context.AddRequestHeaderRemove(InternalServiceAuthDefaults.HeaderName);
            context.AddResponseTransform(RewriteLocationAsync);
        });

    /// <summary>
    /// A Location that names the backend's own host (http://orders-api:8080/v1/orders/{id}) would
    /// hand the caller an internal address. Orders.Api writes a relative Location today
    /// (/v1/orders/{id}), which the caller resolves against the URL it called, the gateway's, so
    /// this changes nothing now. It's here so that a later change to an absolute Location can't leak
    /// the internal host: an absolute Location on the proxied destination's host becomes relative.
    /// Chosen over X-Forwarded-Host/Proto because Orders.Api would then have to trust forwarded
    /// headers, and only from the gateway's network, to build a URL it doesn't need to build.
    /// Locations on any other host are left alone.
    /// </summary>
    public static ValueTask RewriteLocationAsync(ResponseTransformContext context)
    {
        var headers = context.HttpContext.Response.Headers;
        var destination = context.HttpContext.GetReverseProxyFeature().ProxiedDestination?.Model.Config.Address;
        if (headers.Location.ToString() is { Length: > 0 } location
            && destination is not null
            && RewriteLocation(location, destination) is { } rewritten)
        {
            headers.Location = rewritten;
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>The relative form of <paramref name="location"/> when it is an absolute http(s) URL
    /// on <paramref name="destinationAddress"/>'s scheme, host and port; otherwise null.</summary>
    public static string? RewriteLocation(string location, string destinationAddress)
    {
        // RelativeOrAbsolute would read "/v1/orders/x" as an absolute file:// URI on Linux; only an
        // explicit http(s) URL is absolute here.
        if (!location.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !location.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!Uri.TryCreate(location, UriKind.Absolute, out var absolute) || !Uri.TryCreate(destinationAddress, UriKind.Absolute, out var destination))
        {
            return null;
        }

        return Uri.Compare(absolute, destination, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0
            ? absolute.PathAndQuery + absolute.Fragment
            : null;
    }
}
