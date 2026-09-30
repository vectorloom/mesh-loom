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
                ["client_id"] = "partner-storefront",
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
}
