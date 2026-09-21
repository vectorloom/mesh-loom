namespace Orders.Api.Auth;

public static class TokenEndpoints
{
    /// <summary>
    /// Deliberately not under /v1 -- this is an OAuth2 infrastructure endpoint (RFC 6749 client
    /// credentials grant), not a versioned business API, the same reasoning LegacyErp.Adapter's
    /// SubmitOrderRecord uses for staying outside /v1 (docs/architecture.md).
    /// </summary>
    public static void MapTokenEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost("/connect/token", async (HttpRequest request, PartnerTokenService tokenService) =>
        {
            if (!request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "invalid_request" });
            }

            var form = await request.ReadFormAsync();
            var grantType = form["grant_type"].ToString();
            var clientId = form["client_id"].ToString();
            var clientSecret = form["client_secret"].ToString();

            if (grantType != "client_credentials" || string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
            {
                return Results.BadRequest(new { error = "invalid_request" });
            }

            if (!tokenService.TryIssueToken(clientId, clientSecret, out var token, out var expiresIn))
            {
                return Results.Json(new { error = "invalid_client" }, statusCode: StatusCodes.Status401Unauthorized);
            }

            return Results.Ok(new { access_token = token, token_type = "Bearer", expires_in = expiresIn });
        })
        .WithName("PartnerClientCredentialsToken")
        .WithSummary("OAuth2 client-credentials token endpoint (RFC 6749) for partner integrations calling Orders.Api directly.")
        .Produces(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status401Unauthorized);
    }
}
