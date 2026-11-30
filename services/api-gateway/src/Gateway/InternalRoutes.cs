namespace Gateway;

/// <summary>
/// /v1/internal/** is Orders.Api's worker- and saga-facing surface (X-Internal-Api-Key): it is never
/// reachable through the public edge (Milestone 7). This middleware runs before routing,
/// authentication and the proxy, so the answer is a 404 whatever the request carries (a partner
/// token, the real internal key, both, neither) and Orders.Api is never called. It is a deny rule of
/// its own rather than "no route matches": a catch-all route added to the YARP configuration later
/// can't open these paths by accident (Gateway.Tests checks exactly that). In Azure, APIM simply
/// doesn't publish these operations, and Orders.Api isn't publicly reachable at all.
/// </summary>
public static class InternalRoutes
{
    public const string Prefix = "/v1/internal";

    public static IApplicationBuilder UseInternalRoutesDenied(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (IsInternal(context.Request.Path.Value))
            {
                await GatewayProblems.WriteAsync(context, StatusCodes.Status404NotFound, "Not found.");
                return;
            }

            await next(context);
        });

    /// <summary>
    /// True for /v1/internal and anything under it, compared the way a lenient backend might read
    /// the path: case-insensitively, with an encoded slash decoded (Kestrel leaves %2F encoded) and
    /// runs of slashes collapsed. Kestrel has already removed dot segments.
    /// </summary>
    public static bool IsInternal(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var decoded = path.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase)
            .Replace("%5C", "/", StringComparison.OrdinalIgnoreCase)
            .Replace('\\', '/');
        while (decoded.Contains("//", StringComparison.Ordinal))
        {
            decoded = decoded.Replace("//", "/", StringComparison.Ordinal);
        }

        return decoded.Equals(Prefix, StringComparison.OrdinalIgnoreCase)
            || decoded.Equals(Prefix + "/", StringComparison.OrdinalIgnoreCase)
            || decoded.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase);
    }
}
