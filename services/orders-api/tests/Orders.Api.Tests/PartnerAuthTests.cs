using System.Net;
using System.Net.Http.Json;
using Orders.Contracts;

namespace Orders.Api.Tests;

/// <summary>
/// The /v1/orders route group is a "basic OAuth client-credentials protected route group
/// representing the 'partner interfaces'" (docs/build-instructions.md, Milestone 2) -- confirm
/// that protection is real, not just declared.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class PartnerAuthTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task PostOrder_WithoutBearerToken_Returns401()
    {
        var client = fixture.CreateClient();
        var request = new CreateOrderRequest("customer-1", [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 10m)], TestOrderData.PaymentMethodToken, TestOrderData.Shipping);

        var response = await client.PostAsJsonAsync("/v1/orders", request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenEndpoint_WithWrongSecret_Returns401()
    {
        var client = fixture.CreateClient();

        var response = await client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = OrdersApiFixture.PartnerClientId,
                ["client_secret"] = "wrong-secret",
            }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenEndpoint_WithValidCredentials_IssuesTokenThatAuthorizes()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var request = new CreateOrderRequest("customer-1", [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 10m)], TestOrderData.PaymentMethodToken, TestOrderData.Shipping);

        var response = await client.PostAsJsonAsync("/v1/orders", request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task TheStorefrontsOwnClient_GetsATokenThatAuthorizes()
    {
        var client = await fixture.CreateAuthorizedClientAsync(OrdersApiFixture.StorefrontClientId, OrdersApiFixture.StorefrontClientSecret);

        var response = await client.GetAsync($"/v1/orders/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode); // authorized, the order just doesn't exist
    }

    [Fact]
    public async Task OneClientsSecret_DoesNotWorkForAnother()
    {
        var response = await fixture.CreateClient().PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = OrdersApiFixture.StorefrontClientId,
                ["client_secret"] = OrdersApiFixture.PartnerClientSecret,
            }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>Milestone 5: the signing key and client secrets are secrets, so the committed
    /// appsettings.json must hold neither (they come from user-secrets or infra/.env).</summary>
    [Fact]
    public void CommittedAppSettings_HoldNoSigningKeyOrClientSecrets()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        using var settings = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var partnerAuth = settings.RootElement.GetProperty("PartnerAuth");

        Assert.False(partnerAuth.TryGetProperty("SigningKey", out _));
        Assert.False(partnerAuth.TryGetProperty("Clients", out _));
    }

    [Theory]
    [InlineData(null, "partner-storefront", "secret")]
    [InlineData("too-short", "partner-storefront", "secret")]
    [InlineData("0123456789abcdef0123456789abcdef", null, null)]
    [InlineData("0123456789abcdef0123456789abcdef", "partner-storefront", "")]
    public void StartupFailsFast_WithoutASigningKeyOrClients(string? signingKey, string? clientId, string? secret)
    {
        var options = new Auth.PartnerAuthOptions { Issuer = "i", Audience = "a", SigningKey = signingKey };
        if (clientId is not null)
        {
            options.Clients[clientId] = secret!;
        }

        var ex = Assert.Throws<InvalidOperationException>(() => Auth.PartnerAuthOptions.ThrowIfNotConfigured(options));
        Assert.Contains("dotnet user-secrets set", ex.Message);
    }
}
