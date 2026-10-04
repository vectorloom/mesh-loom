using System.Text;

namespace Orders.Api.Auth;

/// <summary>
/// Configuration for the partner-facing OAuth2 client-credentials flow (docs/build-instructions.md,
/// "A basic OAuth client-credentials protected route group representing the 'partner
/// interfaces'"). This is a local, sample-scoped identity provider standing in for a real one
/// (Entra ID, etc.) -- see docs/coding-standards.md, "Security hardening".
/// <para>
/// Since Milestone 5 only Issuer and Audience are in appsettings.json. The signing key and every
/// client secret come from user-secrets (dotnet run) or infra/.env (compose), with no defaults:
/// see <see cref="ThrowIfNotConfigured"/> and the README's "Required secrets".
/// </para>
/// </summary>
public class PartnerAuthOptions
{
    public const string SectionName = "PartnerAuth";

    /// <summary>HMAC-SHA256 needs a key of at least 256 bits.</summary>
    public const int MinSigningKeyBytes = 32;

    public required string Issuer { get; set; }

    public required string Audience { get; set; }

    public string? SigningKey { get; set; }

    /// <summary>Client ID -> client secret: the partner client(s) and, since Milestone 5, the
    /// first-party Storefront ("storefront-web").</summary>
    public Dictionary<string, string> Clients { get; set; } = [];

    /// <summary>Fails startup, naming the commands that fix it, when the signing key is missing or
    /// too short or no client is configured.</summary>
    public static void ThrowIfNotConfigured(PartnerAuthOptions options)
    {
        const string fix =
            "For a local run: dotnet user-secrets set \"PartnerAuth:SigningKey\" \"<at least 32 random characters>\" and " +
            "dotnet user-secrets set \"PartnerAuth:Clients:<client id>\" \"<secret>\" --project services/orders-api/src/Orders.Api. " +
            "In docker-compose they come from infra/.env (ORDERS_PARTNER_SIGNING_KEY, PARTNER_CLIENT_SECRET, STOREFRONT_CLIENT_SECRET; see infra/.env.example).";

        if (string.IsNullOrWhiteSpace(options.SigningKey) || Encoding.UTF8.GetByteCount(options.SigningKey) < MinSigningKeyBytes)
        {
            throw new InvalidOperationException($"PartnerAuth:SigningKey is not configured or shorter than {MinSigningKeyBytes} bytes. {fix}");
        }

        if (options.Clients.Count == 0 || options.Clients.Values.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException($"PartnerAuth:Clients has no client, or a client without a secret. {fix}");
        }
    }
}
