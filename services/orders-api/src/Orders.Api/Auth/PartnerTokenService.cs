using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Orders.Api.Auth;

/// <summary>
/// Issues short-lived JWTs for the OAuth2 client-credentials flow partner integrations use to
/// call Orders.Api directly, instead of going through the browser-facing storefront (added in a
/// later milestone). A real deployment would swap this for a real identity provider.
/// </summary>
public class PartnerTokenService(IOptions<PartnerAuthOptions> options)
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(30);

    public bool TryIssueToken(string clientId, string clientSecret, out string token, out int expiresInSeconds)
    {
        token = string.Empty;
        expiresInSeconds = 0;

        var opts = options.Value;
        if (!opts.Clients.TryGetValue(clientId, out var expectedSecret) || !SecretsMatch(expectedSecret, clientSecret))
        {
            return false;
        }

        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(opts.SigningKey!));
        var credentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);

        Claim[] claims =
        [
            new Claim(PartnerClaims.ClientId, clientId),
            new Claim(PartnerClaims.Scope, PartnerClaims.OrdersScope),
        ];

        var now = DateTime.UtcNow;
        var jwt = new JwtSecurityToken(
            issuer: opts.Issuer,
            audience: opts.Audience,
            claims: claims,
            notBefore: now,
            expires: now.Add(TokenLifetime),
            signingCredentials: credentials);

        token = new JwtSecurityTokenHandler().WriteToken(jwt);
        expiresInSeconds = (int)TokenLifetime.TotalSeconds;
        return true;
    }

    /// <summary>Hashed, then compared in constant time, so timing reveals neither the secret nor
    /// its length (the same approach as the internal API key).</summary>
    private static bool SecretsMatch(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)),
            SHA256.HashData(Encoding.UTF8.GetBytes(actual)));
}
