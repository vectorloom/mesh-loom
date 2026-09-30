using System.Net;
using System.Net.Http.Json;
using Shipping.Contracts;

namespace Shipping.Api.Tests;

/// <summary>
/// POST /v1/shipments is idempotent, keyed by OrderId (docs/coding-standards.md,
/// "Idempotent consumers"): calling it twice for the same order must not create a second
/// shipment.
/// </summary>
[Collection(ShippingApiCollection.Name)]
public class ShipmentIdempotencyTests(ShippingApiFixture fixture)
{
    [Fact]
    public async Task CreatingTwiceWithSameOrderId_ReturnsSameShipment()
    {
        var client = fixture.CreateInternalClient();
        var request = new CreateShipmentRequest(Guid.NewGuid(), "Ada Lovelace", "1 Analytical Engine Way");

        var firstResponse = await client.PostAsJsonAsync("/v1/shipments", request);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        var first = await firstResponse.Content.ReadFromJsonAsync<ShipmentResponse>();

        var secondResponse = await client.PostAsJsonAsync("/v1/shipments", request);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        var second = await secondResponse.Content.ReadFromJsonAsync<ShipmentResponse>();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first!.Id, second!.Id);

        var getResponse = await client.GetAsync($"/v1/shipments/{request.OrderId}");
        var fetched = await getResponse.Content.ReadFromJsonAsync<ShipmentResponse>();
        Assert.Equal(first.Id, fetched!.Id);
    }
}
