using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.ServiceAuth;

/// <summary>
/// Validates the <see cref="InternalServiceAuthDefaults.HeaderName"/> header against
/// InternalAuth:ApiKey. Both values are SHA-256 hashed before a
/// <see cref="CryptographicOperations.FixedTimeEquals"/> comparison, so neither the key's
/// contents nor its length leak through response timing. A missing header yields NoResult (so
/// another scheme, e.g. Orders.Api's partner JwtBearer, can still authenticate the request);
/// the challenge for any endpoint requiring <see cref="InternalServiceAuthDefaults.PolicyName"/>
/// is a 401 ProblemDetails. The key itself is never logged.
/// </summary>
public sealed class InternalApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    IOptionsMonitor<InternalAuthOptions> internalAuthOptions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, loggerFactory, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(InternalServiceAuthDefaults.HeaderName, out var values)
            || string.IsNullOrEmpty(values.ToString()))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var expectedKey = internalAuthOptions.CurrentValue.ApiKey;
        if (string.IsNullOrEmpty(expectedKey))
        {
            Logger.LogWarning(
                "Rejected internal request to {Path}: {ConfigKey} is not configured on this service.",
                Request.Path,
                $"{InternalAuthOptions.SectionName}:{nameof(InternalAuthOptions.ApiKey)}");
            return Task.FromResult(AuthenticateResult.Fail("Internal API key is not configured."));
        }

        if (!KeysMatch(values.ToString(), expectedKey))
        {
            Logger.LogWarning("Rejected internal request to {Path}: invalid {Header}.", Request.Path, InternalServiceAuthDefaults.HeaderName);
            return Task.FromResult(AuthenticateResult.Fail("Invalid internal API key."));
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "internal-service")], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Missing or invalid internal API key.",
                detail: $"This endpoint is for internal services only and requires a valid '{InternalServiceAuthDefaults.HeaderName}' header.")
            .ExecuteAsync(Context);

    private static bool KeysMatch(string provided, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(provided)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
}
