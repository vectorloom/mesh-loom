using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Gateway.Tests;

/// <summary>
/// JWT validation at the edge: a valid partner token is routed with its Authorization and
/// Idempotency-Key intact (Orders.Api validates it again); anything else is a 401 ProblemDetails
/// from the gateway, and the backend never sees the request.
/// </summary>
public sealed class EdgeAuthenticationTests : IAsyncLifetime
{
    private GatewayApp _app = null!;

    public async Task InitializeAsync() => _app = await GatewayApp.StartAsync();

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task AValidToken_IsRouted_WithAuthorizationAndIdempotencyKeyUnchanged()
    {
        var token = GatewayApp.Token("partner-a");
        var client = _app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/orders") { Content = JsonContent.Create(new { customerId = "c-1" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", "checkout:1234");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var received = Assert.Single(_app.Backend.Requests);
        Assert.Equal(("POST", "/v1/orders"), (received.Method, received.Path));
        Assert.Equal($"Bearer {token}", received.Headers["Authorization"]);
        Assert.Equal("checkout:1234", received.Headers["Idempotency-Key"]);
        Assert.StartsWith("application/json", received.Headers["Content-Type"], StringComparison.Ordinal);
        Assert.Equal("application/json", received.Headers["Accept"]);
        Assert.Equal("c-1", JsonDocument.Parse(received.Body).RootElement.GetProperty("customerId").GetString());
    }

    [Theory]
    [InlineData("GET", "/v1/orders?customerId=c-1")]
    [InlineData("GET", "/v1/orders/9a4cfb44-3ec4-4f63-8f8e-0b1b3b2f5d10")]
    public async Task EveryPartnerRead_IsRouted_WithItsQuery(string method, string url)
    {
        var response = await _app.CreatePartnerClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), url));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = Assert.Single(_app.Backend.Requests);
        Assert.Equal(url, received.Path + received.Query);
    }

    public static TheoryData<string, string?> RejectedTokens() => new()
    {
        { "missing", null },
        { "not a JWT", "not-a-jwt" },
        { "signed with another key", GatewayApp.Token(signingKey: new string('k', 64)) },
        { "expired", GatewayApp.Token(expires: DateTime.UtcNow.AddMinutes(-10)) },
        { "another issuer", GatewayApp.Token(issuer: "someone-else") },
        { "another audience", GatewayApp.Token(audience: "someone-else") },
        { "without the partner.orders scope", GatewayApp.Token(scope: "partner.read") },
        { "without a scope", GatewayApp.Token(scope: null) },
        { "without a client_id", GatewayApp.Token(clientId: null) },
    };

    [Theory]
    [MemberData(nameof(RejectedTokens))]
    public async Task AnythingButAValidPartnerToken_Is401ProblemDetails_AndNeverReachesTheBackend(string why, string? token)
    {
        var client = _app.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        foreach (var request in new[]
                 {
                     new HttpRequestMessage(HttpMethod.Post, "/v1/orders") { Content = JsonContent.Create(new { customerId = "c-1" }) },
                     new HttpRequestMessage(HttpMethod.Get, "/v1/orders?customerId=c-1"),
                     new HttpRequestMessage(HttpMethod.Get, $"/v1/orders/{Guid.NewGuid()}"),
                 })
        {
            var response = await client.SendAsync(request);

            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{why}: {request.Method} {request.RequestUri} was {(int)response.StatusCode}.");
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(401, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetInt32());
            Assert.Contains("Bearer", response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        }

        Assert.Empty(_app.Backend.Requests);
    }

    [Fact]
    public async Task TheTokenEndpoint_IsAnonymous_AndForwardsTheForm()
    {
        var response = await _app.CreateClient().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "partner-a",
            ["client_secret"] = "s3cret",
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = Assert.Single(_app.Backend.Requests);
        Assert.Equal("/connect/token", received.Path);
        Assert.Contains("grant_type=client_credentials", received.Body, StringComparison.Ordinal);
    }
}
