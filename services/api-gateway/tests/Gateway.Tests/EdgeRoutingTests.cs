using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BuildingBlocks.ServiceAuth;

namespace Gateway.Tests;

/// <summary>
/// What the edge exposes: /v1/internal/** never (404 with or without a token or the internal key,
/// the backend never called, even with a catch-all route configured), the internal key stripped on
/// the routes that are open, unknown paths 404, and a Location that points at the gateway.
/// </summary>
public sealed class EdgeRoutingTests : IAsyncLifetime
{
    private GatewayApp _app = null!;

    public async Task InitializeAsync() => _app = await GatewayApp.StartAsync();

    public async Task DisposeAsync() => await _app.DisposeAsync();

    public static TheoryData<string, string> InternalRequests() => new()
    {
        { "PUT", $"/v1/internal/orders/{Guid.NewGuid()}/status" },
        { "GET", $"/v1/internal/orders/{Guid.NewGuid()}/payment-method" },
        { "POST", $"/v1/internal/orders/{Guid.NewGuid()}/approve" },
        { "GET", "/v1/internal" },
        { "GET", "/V1/Internal/orders" },
        { "GET", "//v1/internal/orders" },
        { "GET", "/v1//internal/orders" },
        { "GET", "/v1%2Finternal/orders" },
        { "GET", "/v1/%69nternal/orders" },
    };

    [Theory]
    [MemberData(nameof(InternalRequests))]
    public async Task Internal_Is404_WithOrWithoutTheInternalKeyAndAToken_AndNeverReachesTheBackend(string method, string path)
    {
        foreach (var (withKey, withToken) in new[] { (false, false), (true, false), (false, true), (true, true) })
        {
            var client = withToken ? _app.CreatePartnerClient() : _app.CreateClient();
            using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(new { status = "Completed" }) };
            if (withKey)
            {
                request.Headers.Add(InternalServiceAuthDefaults.HeaderName, GatewayApp.InternalApiKey);
            }

            var response = await client.SendAsync(request);

            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{method} {path} (key: {withKey}, token: {withToken}) was {(int)response.StatusCode}.");
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }

        Assert.Empty(_app.Backend.Requests);
    }

    /// <summary>The deny rule doesn't depend on "no route matches": a catch-all route forwarding
    /// everything to Orders.Api, as someone might add later, still doesn't open /v1/internal.</summary>
    [Fact]
    public async Task Internal_StaysBlocked_EvenWithACatchAllRoute()
    {
        await using var app = await GatewayApp.StartAsync(new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:everything:ClusterId"] = "orders-api",
            ["ReverseProxy:Routes:everything:Match:Path"] = "{**catch-all}",
        });
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/v1/internal/orders/{Guid.NewGuid()}/status");
        request.Headers.Add(InternalServiceAuthDefaults.HeaderName, GatewayApp.InternalApiKey);

        var internalResponse = await app.CreateClient().SendAsync(request);
        var other = await app.CreateClient().GetAsync("/swagger/index.html");

        Assert.Equal(HttpStatusCode.NotFound, internalResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode); // the catch-all does forward the rest
        Assert.DoesNotContain(app.Backend.Requests, r => r.Path.Contains("internal", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("/v1/internal/orders/x", true)]
    [InlineData("/v1/internal", true)]
    [InlineData("/v1/internal/", true)]
    [InlineData("/V1/INTERNAL/x", true)]
    [InlineData("//v1///internal/x", true)]
    [InlineData("/v1%2finternal/x", true)]
    [InlineData("/v1%5Cinternal/x", true)]
    [InlineData("/v1/orders", false)]
    [InlineData("/v1/internals", false)]
    [InlineData("/v1/orders/internal", false)]
    [InlineData("", false)]
    public void IsInternal(string path, bool expected) => Assert.Equal(expected, InternalRoutes.IsInternal(path));

    [Fact]
    public async Task AnInboundInternalKey_IsStripped_OnEveryOpenRoute()
    {
        var partner = _app.CreatePartnerClient();
        partner.DefaultRequestHeaders.Add(InternalServiceAuthDefaults.HeaderName, GatewayApp.InternalApiKey);
        var anonymous = _app.CreateClient();
        anonymous.DefaultRequestHeaders.Add(InternalServiceAuthDefaults.HeaderName, GatewayApp.InternalApiKey);

        await partner.PostAsJsonAsync("/v1/orders", new { customerId = "c-1" });
        await partner.GetAsync("/v1/orders?customerId=c-1");
        await partner.GetAsync($"/v1/orders/{Guid.NewGuid()}");
        await anonymous.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" }));

        Assert.Equal(4, _app.Backend.Requests.Count);
        Assert.All(_app.Backend.Requests, r => Assert.False(r.Headers.ContainsKey(InternalServiceAuthDefaults.HeaderName), $"{r.Method} {r.Path} carried the internal key."));
    }

    [Theory]
    [InlineData("GET", "/")]
    [InlineData("GET", "/swagger/index.html")]
    [InlineData("GET", "/v1/products")]
    [InlineData("GET", "/v2/orders")]
    [InlineData("GET", "/erp/SubmitOrderRecord")]
    [InlineData("DELETE", "/v1/orders/9a4cfb44-3ec4-4f63-8f8e-0b1b3b2f5d10")]
    [InlineData("PUT", "/v1/orders")]
    [InlineData("GET", "/connect/token")]
    public async Task AnythingElse_Is404_AndNeverReachesTheBackend(string method, string path)
    {
        var response = await _app.CreatePartnerClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty(_app.Backend.Requests);
    }

    [Fact]
    public async Task Location_FromARelativeBackendLocation_ResolvesToTheGateway()
    {
        var client = _app.CreatePartnerClient();

        var response = await client.PostAsJsonAsync("/v1/orders", new { customerId = "c-1" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.False(location.IsAbsoluteUri);
        var resolved = new Uri(client.BaseAddress!, location);
        Assert.Equal(client.BaseAddress!.Authority, resolved.Authority);
        var orderId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("orderId").GetGuid();
        Assert.Equal($"/v1/orders/{orderId}", resolved.AbsolutePath);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(resolved)).StatusCode); // and it routes
    }

    [Fact]
    public async Task Location_NamingTheBackendsHost_IsRewrittenToPointAtTheGateway()
    {
        _app.Backend.AbsoluteLocation = true;
        var client = _app.CreatePartnerClient();

        var response = await client.PostAsJsonAsync("/v1/orders", new { customerId = "c-1" });

        var location = response.Headers.Location!;
        Assert.False(location.IsAbsoluteUri, $"Location {location} still names a host.");
        Assert.DoesNotContain(new Uri(_app.Backend.Address).Authority, location.ToString(), StringComparison.Ordinal);
        Assert.StartsWith("/v1/orders/", location.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://orders-api:8080/v1/orders/1", "http://orders-api:8080", "/v1/orders/1")]
    [InlineData("HTTP://Orders-Api:8080/v1/orders/1?x=1", "http://orders-api:8080/", "/v1/orders/1?x=1")]
    [InlineData("http://orders-api:8081/v1/orders/1", "http://orders-api:8080", null)]
    [InlineData("https://partner.example/callback", "http://orders-api:8080", null)]
    [InlineData("/v1/orders/1", "http://orders-api:8080", null)]
    public void RewriteLocation(string location, string destination, string? expected) =>
        Assert.Equal(expected, ProxyTransforms.RewriteLocation(location, destination));

    [Fact]
    public async Task ABackendSlowerThanTheActivityTimeout_Is504ProblemDetails()
    {
        await using var app = await GatewayApp.StartAsync(new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:orders-api:HttpRequest:ActivityTimeout"] = "00:00:01",
        });
        app.Backend.Delay = TimeSpan.FromSeconds(5);

        var response = await app.CreatePartnerClient().PostAsJsonAsync("/v1/orders", new { customerId = "c-1" });

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }
}
