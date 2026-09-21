using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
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
        if (!opts.Clients.TryGetValue(clientId, out var expectedSecret)
            || !string.Equals(expectedSecret, clientSecret, StringComparison.Ordinal))
        {
            return false;
        }

        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(opts.SigningKey));
        var credentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);

        Claim[] claims =
        [
            new Claim("client_id", clientId),
            new Claim("scope", "partner.orders"),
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
}
