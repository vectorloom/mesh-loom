namespace BuildingBlocks.ServiceAuth;

/// <summary>
/// Names shared by both ends of a service-to-service call: the Enterprise Systems APIs (and
/// Orders.Api's internal endpoints) that validate the key, and the Processing-layer workers that
/// send it. See docs/coding-standards.md ("Service-to-service calls ... protect them with a
/// shared local API key ... a real Azure deployment would replace this with managed identities").
/// </summary>
public static class InternalServiceAuthDefaults
{
    public const string AuthenticationScheme = "InternalApiKey";

    public const string PolicyName = "InternalService";

    public const string HeaderName = "X-Internal-Api-Key";
}

public sealed class InternalAuthOptions
{
    public const string SectionName = "InternalAuth";

    /// <summary>Supplied via user-secrets locally and INTERNAL_API_KEY (infra/.env) in
    /// docker-compose -- never committed.</summary>
    public string? ApiKey { get; set; }
}
