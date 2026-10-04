using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Storefront.Web.Downstream;

/// <summary>
/// The Storefront's own OAuth2 client-credentials client on Orders.Api ("storefront-web", scope
/// partner.orders). The secret comes from user-secrets or infra/.env (STOREFRONT_CLIENT_SECRET),
/// never appsettings.json. Server-side only: no token, secret or downstream URL reaches the
/// browser.
/// </summary>
public sealed class OrdersApiAuthOptions
{
    public const string SectionName = "OrdersApi";

    public string ClientId { get; set; } = "storefront-web";

    public string? ClientSecret { get; set; }

    /// <summary>A cached token is replaced this long before it expires, so a call never carries
    /// one that lapses in flight.</summary>
    public TimeSpan RefreshBeforeExpiry { get; set; } = TimeSpan.FromMinutes(1);

    public static void ThrowIfNotConfigured(OrdersApiAuthOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            throw new InvalidOperationException(
                "OrdersApi:ClientSecret is not configured. For a local run: dotnet user-secrets set \"OrdersApi:ClientSecret\" \"<value>\" " +
                "--project services/storefront-web/src/Storefront.Web (the same value as Orders.Api's PartnerAuth:Clients:storefront-web). " +
                "In docker-compose it comes from infra/.env (STOREFRONT_CLIENT_SECRET; see infra/.env.example).");
        }
    }
}

public sealed record PartnerAccessToken(string Value, DateTimeOffset ExpiresAt);

/// <summary>Typed client for Orders.Api's POST /connect/token, on the same resilient pipeline
/// (retrying it is safe: it only issues a token).</summary>
public sealed class PartnerTokenClient(HttpClient http, IOptions<OrdersApiAuthOptions> options, TimeProvider time)
{
    public async Task<PartnerAccessToken> RequestTokenAsync(CancellationToken cancellationToken)
    {
        var auth = options.Value;
        using var response = await http.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = auth.ClientId,
            ["client_secret"] = auth.ClientSecret ?? string.Empty,
        }), cancellationToken);
        await DownstreamApiException.ThrowIfFailedAsync(response, OrdersApiClient.Api, "POST /connect/token", cancellationToken);

        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken);
        if (token?.AccessToken is not { Length: > 0 } || token.ExpiresIn <= 0)
        {
            throw new DownstreamApiException(OrdersApiClient.Api, "POST /connect/token (unusable response)", HttpStatusCode.BadGateway, []);
        }

        return new PartnerAccessToken(token.AccessToken, time.GetUtcNow().AddSeconds(token.ExpiresIn));
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

/// <summary>
/// Caches the Storefront's client-credentials token for every request (a singleton), and fetches
/// a new one when there is none, when it is within <see cref="OrdersApiAuthOptions.RefreshBeforeExpiry"/>
/// of expiring, or after Orders.Api rejected it. Concurrent callers share one fetch.
/// </summary>
public sealed class PartnerTokenProvider(IServiceProvider services, IOptions<OrdersApiAuthOptions> options, TimeProvider time)
{
    private readonly SemaphoreSlim _fetch = new(1, 1);
    private PartnerAccessToken? _token;

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        if (Usable(_token) is { } cached)
        {
            return cached;
        }

        await _fetch.WaitAsync(cancellationToken);
        try
        {
            if (Usable(_token) is { } fetchedMeanwhile)
            {
                return fetchedMeanwhile;
            }

            // The typed client is transient: resolved per fetch, so the singleton never pins one
            // HttpMessageHandler for the process lifetime.
            _token = await services.GetRequiredService<PartnerTokenClient>().RequestTokenAsync(cancellationToken);
            return _token.Value;
        }
        finally
        {
            _fetch.Release();
        }
    }

    /// <summary>Forgets <paramref name="rejected"/>, if it is still the cached token.</summary>
    public void Invalidate(string rejected)
    {
        var current = _token;
        if (current?.Value == rejected)
        {
            Interlocked.CompareExchange(ref _token, null, current);
        }
    }

    private string? Usable(PartnerAccessToken? token) =>
        token is not null && time.GetUtcNow() < token.ExpiresAt - options.Value.RefreshBeforeExpiry ? token.Value : null;
}

/// <summary>
/// Adds the cached token to every Orders.Api call. On a 401 (the token was revoked, or Orders.Api
/// restarted with a new signing key) it drops the token and tries once more with a fresh one.
/// </summary>
public sealed class PartnerTokenHandler(PartnerTokenProvider tokens) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Buffered, so the body can be sent again on the retry below.
        if (request.Content is not null)
        {
            await request.Content.LoadIntoBufferAsync(cancellationToken);
        }

        var token = await tokens.GetTokenAsync(cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        tokens.Invalidate(token);
        var retry = await CloneAsync(request, cancellationToken);
        retry.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetTokenAsync(cancellationToken));
        return await base.SendAsync(retry, cancellationToken);
    }

    private static async Task<HttpRequestMessage> CloneAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri) { Version = request.Version };
        foreach (var (name, values) in request.Headers)
        {
            clone.Headers.TryAddWithoutValidation(name, values);
        }

        if (request.Content is not null)
        {
            clone.Content = new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(cancellationToken));
            foreach (var (name, values) in request.Content.Headers)
            {
                clone.Content.Headers.TryAddWithoutValidation(name, values);
            }
        }

        foreach (var option in request.Options)
        {
            clone.Options.TryAdd(option.Key, option.Value);
        }

        return clone;
    }
}
