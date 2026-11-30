using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Gateway.Tests;

/// <summary>
/// The per-client limit (partitioned by the validated client_id), its per-client overrides, and the
/// stricter per-IP limit on /connect/token. A rejection is a 429 ProblemDetails with Retry-After and
/// never reaches the backend; one client at its limit leaves every other client alone.
/// </summary>
public sealed class EdgeRateLimitingTests : IAsyncLifetime
{
    private GatewayApp _app = null!;

    public async Task InitializeAsync() => _app = await GatewayApp.StartAsync(new Dictionary<string, string?>
    {
        ["Gateway:RateLimiting:PerClient:PermitLimit"] = "3",
        ["Gateway:RateLimiting:PerClient:Window"] = "00:01:00",
        ["Gateway:RateLimiting:Clients:storefront-web:PermitLimit"] = "8",
        ["Gateway:RateLimiting:Clients:storefront-web:Window"] = "00:01:00",
        ["Gateway:RateLimiting:Clients:partner-small:PermitLimit"] = "1",
        ["Gateway:RateLimiting:Clients:partner-small:Window"] = "00:01:00",
        ["Gateway:RateLimiting:TokenPerIp:PermitLimit"] = "2",
        ["Gateway:RateLimiting:TokenPerIp:Window"] = "00:01:00",
    });

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task OneClientAtItsLimit_Gets429WithRetryAfter_WhileAnotherClientIsUnaffected()
    {
        var noisy = _app.CreatePartnerClient("partner-a");
        var other = _app.CreatePartnerClient("partner-b");

        var allowed = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            allowed.Add((await noisy.GetAsync("/v1/orders?customerId=c-1")).StatusCode);
        }

        var rejected = await noisy.PostAsJsonAsync("/v1/orders", new { customerId = "c-1" });
        var otherClient = await other.GetAsync("/v1/orders?customerId=c-1");

        Assert.All(allowed, status => Assert.Equal(HttpStatusCode.OK, status));
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        Assert.Equal(429, (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetInt32());
        var retryAfter = rejected.Headers.RetryAfter?.Delta;
        Assert.NotNull(retryAfter);
        Assert.InRange(retryAfter.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, otherClient.StatusCode);

        // The rejected POST never reached the backend: 3 reads from partner-a, 1 from partner-b.
        Assert.Equal(4, _app.Backend.Requests.Count);
        Assert.DoesNotContain(_app.Backend.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task PerClientOverrides_AreHonored_InBothDirections()
    {
        var storefront = _app.CreatePartnerClient("storefront-web");
        var small = _app.CreatePartnerClient("partner-small");

        var storefrontStatuses = new List<HttpStatusCode>();
        for (var i = 0; i < 9; i++)
        {
            storefrontStatuses.Add((await storefront.GetAsync("/v1/orders?customerId=c-1")).StatusCode);
        }

        var smallStatuses = new List<HttpStatusCode>();
        for (var i = 0; i < 2; i++)
        {
            smallStatuses.Add((await small.GetAsync("/v1/orders?customerId=c-1")).StatusCode);
        }

        // storefront-web: its own 8, far above the default 3; partner-small: its own 1, below it.
        Assert.Equal(8, storefrontStatuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(HttpStatusCode.TooManyRequests, storefrontStatuses[^1]);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.TooManyRequests], smallStatuses);
    }

    [Fact]
    public async Task ATokenUsedUpByOnePartner_DoesntThrottleTheStorefront()
    {
        var noisy = _app.CreatePartnerClient("partner-a");
        for (var i = 0; i < 5; i++)
        {
            await noisy.GetAsync("/v1/orders?customerId=c-1");
        }

        var storefront = await _app.CreatePartnerClient("storefront-web").GetAsync("/v1/orders?customerId=c-1");

        Assert.Equal(HttpStatusCode.OK, storefront.StatusCode);
    }

    [Fact]
    public async Task TheTokenEndpoint_IsLimitedPerClientIp()
    {
        var first = await TokenRequestFromAsync("203.0.113.10");
        var second = await TokenRequestFromAsync("203.0.113.10");
        var third = await TokenRequestFromAsync("203.0.113.10");
        var anotherIp = await TokenRequestFromAsync("203.0.113.20");

        Assert.Equal([200, 200, 429, 200], new[] { first.Response.StatusCode, second.Response.StatusCode, third.Response.StatusCode, anotherIp.Response.StatusCode });
        Assert.True(third.Response.Headers.ContainsKey("Retry-After"));
        Assert.Equal(3, _app.Backend.Requests.Count(r => r.Path == "/connect/token"));
    }

    /// <summary>TestServer has no real connection, so the client IP is set on the HttpContext.</summary>
    private Task<HttpContext> TokenRequestFromAsync(string ip) =>
        _app.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            context.Request.Method = "POST";
            context.Request.Path = "/connect/token";
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Body = new MemoryStream("grant_type=client_credentials&client_id=partner-a&client_secret=x"u8.ToArray());
        });
}
