using System.Net;
using System.Net.Http.Json;
using FakeShippingCarrier.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace FakeShippingCarrier.Tests;

/// <summary>
/// POST /v1/carrier/shipments is idempotent via the Idempotency-Key header, per
/// docs/coding-standards.md ("Idempotent consumers").
/// </summary>
public class CarrierShipmentIdempotencyTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task CreatingTwiceWithSameIdempotencyKey_ReturnsSameCarrierShipment()
    {
        var client = factory.CreateClient();
        var request = new CreateCarrierShipmentRequest(Guid.NewGuid(), "Grace Hopper", "1 Compiler Lane");
        var idempotencyKey = Guid.NewGuid().ToString();

        var first = await CreateAsync(client, request, idempotencyKey);
        var second = await CreateAsync(client, request, idempotencyKey);

        Assert.Equal(first.CarrierShipmentId, second.CarrierShipmentId);
        Assert.Equal(first.TrackingNumber, second.TrackingNumber);
    }

    [Fact]
    public async Task CreatingWithoutIdempotencyKey_ReturnsBadRequest()
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync(
            "/v1/carrier/shipments",
            new CreateCarrierShipmentRequest(Guid.NewGuid(), "Grace Hopper", "1 Compiler Lane"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static async Task<CarrierShipmentResult> CreateAsync(HttpClient client, CreateCarrierShipmentRequest request, string idempotencyKey)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/carrier/shipments")
        {
            Content = JsonContent.Create(request),
        };
        message.Headers.Add("Idempotency-Key", idempotencyKey);

        var response = await client.SendAsync(message);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CarrierShipmentResult>())!;
    }
}
