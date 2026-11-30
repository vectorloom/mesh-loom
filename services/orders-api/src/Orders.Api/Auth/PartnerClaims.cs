using System.Security.Claims;

namespace Orders.Api.Auth;

/// <summary>The claims PartnerTokenService puts in a partner token, read back on the partner
/// endpoints.</summary>
public static class PartnerClaims
{
    public const string ClientId = "client_id";

    public const string Scope = "scope";

    public const string OrdersScope = "partner.orders";

    /// <summary>
    /// The calling partner client (the token's client_id claim). Milestone 6b scopes the partner
    /// order endpoints to it: a client sees only the orders it created. The "PartnerApi" policy
    /// requires the claim, so on those endpoints this is never null.
    /// </summary>
    public static string? PartnerClientId(this ClaimsPrincipal user) =>
        user.FindFirst(ClientId)?.Value is { Length: > 0 } clientId ? clientId : null;
}
