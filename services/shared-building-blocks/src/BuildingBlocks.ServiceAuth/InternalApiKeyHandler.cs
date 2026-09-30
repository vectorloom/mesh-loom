using Microsoft.Extensions.Options;

namespace BuildingBlocks.ServiceAuth;

/// <summary>
/// Outbound half of internal auth: stamps <see cref="InternalServiceAuthDefaults.HeaderName"/>
/// on every request an HttpClient sends, for the workers' calls to the Enterprise Systems APIs
/// (Milestone 3c/3d). Register via <see cref="ServiceAuthServiceCollectionExtensions.AddInternalApiKeyHandler"/>.
/// Fails fast if the key isn't configured rather than sending a request that is certain to 401.
/// </summary>
public sealed class InternalApiKeyHandler(IOptionsMonitor<InternalAuthOptions> options) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var apiKey = options.CurrentValue.ApiKey;
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new InvalidOperationException(
                $"{InternalAuthOptions.SectionName}:{nameof(InternalAuthOptions.ApiKey)} is not configured.");
        }

        request.Headers.Remove(InternalServiceAuthDefaults.HeaderName);
        request.Headers.Add(InternalServiceAuthDefaults.HeaderName, apiKey);
        return base.SendAsync(request, cancellationToken);
    }
}
