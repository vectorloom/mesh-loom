using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Gateway;

/// <summary>
/// The partner token rules Orders.Api applies, read from the same configuration (PartnerAuth:Issuer
/// and :Audience in appsettings.json, PartnerAuth:SigningKey from infra/.env or user-secrets: the
/// same ORDERS_PARTNER_SIGNING_KEY, no new secret). The gateway only validates; Orders.Api issues.
/// </summary>
public sealed class PartnerTokenValidationOptions
{
    public const string SectionName = "PartnerAuth";

    /// <summary>HMAC-SHA256 needs a key of at least 256 bits (as Orders.Api requires).</summary>
    public const int MinSigningKeyBytes = 32;

    public string Issuer { get; set; } = string.Empty;

    public string Audience { get; set; } = string.Empty;

    public string? SigningKey { get; set; }

    public static void ThrowIfNotConfigured(PartnerTokenValidationOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.SigningKey) || Encoding.UTF8.GetByteCount(options.SigningKey) < MinSigningKeyBytes)
        {
            throw new InvalidOperationException(
                $"PartnerAuth:SigningKey is not configured or shorter than {MinSigningKeyBytes} bytes. It must be Orders.Api's signing key. " +
                "For a local run: dotnet user-secrets set \"PartnerAuth:SigningKey\" \"<Orders.Api's key>\" --project services/api-gateway/src/Gateway. " +
                "In docker-compose it comes from infra/.env (ORDERS_PARTNER_SIGNING_KEY).");
        }

        if (string.IsNullOrWhiteSpace(options.Issuer) || string.IsNullOrWhiteSpace(options.Audience))
        {
            throw new InvalidOperationException("PartnerAuth:Issuer and PartnerAuth:Audience must be Orders.Api's (appsettings.json).");
        }
    }
}

/// <summary>
/// JWT validation at the edge, the analog of APIM's validate-jwt policy (Milestone 7). A request to
/// a partner route without a valid partner token never reaches Orders.Api: missing, malformed,
/// badly signed, expired, wrong issuer or audience, or without the partner.orders scope and a
/// client_id, it gets a 401 ProblemDetails here. A token without the scope is a 401, not a 403: at
/// the edge it isn't a partner token at all. The Authorization header is forwarded unchanged and
/// Orders.Api validates it again (defense in depth: the gateway is not the only lock, and Orders.Api
/// stays safe to reach directly, as tests and E2E do locally).
/// </summary>
public static class EdgeAuthentication
{
    public const string PartnerPolicy = "PartnerApi";

    /// <summary>The claims Orders.Api's PartnerTokenService writes (Orders.Api.Auth.PartnerClaims).</summary>
    public const string ClientIdClaim = "client_id";

    public const string ScopeClaim = "scope";

    public const string OrdersScope = "partner.orders";

    public static IServiceCollection AddEdgeAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<PartnerTokenValidationOptions>(configuration.GetSection(PartnerTokenValidationOptions.SectionName));

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();

        // From the built container's options, not builder.Configuration, so WebApplicationFactory's
        // overrides (applied at Build()) reach it, as in Orders.Api.
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<PartnerTokenValidationOptions>>((options, partnerOptions) =>
            {
                var partner = partnerOptions.Value;

                // Claim names exactly as issued (client_id, scope), not mapped to WS-* URIs.
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = partner.Issuer,
                    ValidAudience = partner.Audience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(partner.SigningKey ?? string.Empty)),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                };
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        var principal = context.Principal;
                        if (principal?.HasClaim(ScopeClaim, OrdersScope) != true
                            || string.IsNullOrEmpty(principal.FindFirst(ClientIdClaim)?.Value))
                        {
                            context.Fail("The token isn't a partner.orders token for a client.");
                        }

                        return Task.CompletedTask;
                    },
                    OnChallenge = async context =>
                    {
                        // A ProblemDetails body instead of JwtBearer's empty 401. The reason is
                        // deliberately generic: which check failed is in the gateway's log, not
                        // in the response.
                        context.HandleResponse();
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.Response.Headers.WWWAuthenticate = "Bearer";
                        await GatewayProblems.WriteAsync(
                            context.HttpContext,
                            StatusCodes.Status401Unauthorized,
                            "A valid partner access token is required.",
                            "Get one from POST /connect/token (client_credentials) and send it as 'Authorization: Bearer <token>'.");
                    },
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(PartnerPolicy, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireClaim(ScopeClaim, OrdersScope)
                .RequireClaim(ClientIdClaim));

        return services;
    }
}
