using System.Net;
using System.Net.Http.Json;
using Shipping.Contracts;

namespace Shipping.Api.Tests;

/// <summary>
/// POST /v1/shipments (called by the shipping worker) requires X-Internal-Api-Key
/// (docs/coding-standards.md, "Service-to-service calls ... are not left wide open even
/// locally"); the shipment lookup stays open.
/// </summary>
[Collection(ShippingApiCollection.Name)]
public class InternalAuthTests(ShippingApiFixture fixture)
{
    [Fact]
    public async Task CreateShipmentWithoutInternalApiKey_Returns401ProblemDetails()
    {
        var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/v1/shipments",
            new CreateShipmentRequest(Guid.NewGuid(), "Ada Lovelace", "1 Analytical Engine Way"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ShipmentLookup_StaysOpenWithoutKey()
    {
        var client = fixture.CreateClient();

        var response = await client.GetAsync($"/v1/shipments/{Guid.NewGuid()}");

        // 404 (no such shipment), not 401: the read endpoint isn't behind the policy.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
