namespace Orders.Api.Auth;

/// <summary>
/// Configuration for the partner-facing OAuth2 client-credentials flow (docs/build-instructions.md,
/// "A basic OAuth client-credentials protected route group representing the 'partner
/// interfaces'"). This is a local, sample-scoped identity provider standing in for a real one
/// (Entra ID, etc.) -- see docs/coding-standards.md, "Security hardening".
/// </summary>
public class PartnerAuthOptions
{
    public const string SectionName = "PartnerAuth";

    public required string Issuer { get; set; }

    public required string Audience { get; set; }

    public required string SigningKey { get; set; }

    /// <summary>Client ID -> client secret. Local dev defaults only -- see appsettings.json.</summary>
    public Dictionary<string, string> Clients { get; set; } = [];
}
