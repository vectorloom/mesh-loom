using System.Net;
using System.Net.Http.Json;
using Inventory.Contracts;

namespace Inventory.Api.Tests;

/// <summary>
/// The reservation endpoints the inventory worker calls require X-Internal-Api-Key
/// (docs/coding-standards.md, "Service-to-service calls ... are not left wide open even
/// locally"); the product catalog stays open for the Storefront.
/// </summary>
[Collection(InventoryApiCollection.Name)]
public class InternalAuthTests(InventoryApiFixture fixture)
{
    [Fact]
    public async Task ReserveWithoutInternalApiKey_Returns401ProblemDetails()
    {
        var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/v1/reservations",
            new ReserveStockRequest(Guid.NewGuid(), [new ReservationLineRequest(Guid.NewGuid(), 1)]));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ReleaseWithWrongInternalApiKey_Returns401()
    {
        var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, "not-the-key");

        var response = await client.PostAsync($"/v1/reservations/{Guid.NewGuid()}/release", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Swagger_AdvertisesInternalKey_OnlyOnReservationEndpoints()
    {
        var json = await fixture.CreateClient().GetStringAsync("/swagger/v1/swagger.json");
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var paths = document.RootElement.GetProperty("paths");

        Assert.True(paths.GetProperty("/v1/reservations").GetProperty("post").TryGetProperty("security", out _));
        Assert.True(paths.GetProperty("/v1/reservations/{id}/release").GetProperty("post").TryGetProperty("security", out _));
        Assert.False(paths.GetProperty("/v1/products").GetProperty("get").TryGetProperty("security", out _));
    }

    [Fact]
    public async Task ProductCatalog_StaysOpenWithoutKey()
    {
        var client = fixture.CreateClient();

        var response = await client.GetAsync("/v1/products");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
