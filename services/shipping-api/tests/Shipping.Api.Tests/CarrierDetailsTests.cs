using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shipping.Contracts;
using Shipping.Infrastructure;

namespace Shipping.Api.Tests;

/// <summary>
/// PUT /v1/shipments/{id}/carrier-details (Milestone 3d): the shipping worker records the
/// carrier's tracking number and estimated delivery date here, and GET /v1/shipments/{orderId}
/// returns them. Internal (X-Internal-Api-Key) and idempotent, like the other worker-facing
/// endpoints.
/// </summary>
[Collection(ShippingApiCollection.Name)]
public class CarrierDetailsTests(ShippingApiFixture fixture)
{
    private static readonly DateOnly Eta = new(2026, 10, 5);

    [Fact]
    public async Task RecordedCarrierDetails_AreReturnedByTheShipmentLookup()
    {
        var client = fixture.CreateInternalClient();
        var shipment = await CreateShipmentAsync(client);
        Assert.Null(shipment.TrackingNumber);
        Assert.Null(shipment.EstimatedDeliveryDate);

        var response = await client.PutAsJsonAsync(
            $"/v1/shipments/{shipment.Id}/carrier-details",
            new RecordCarrierDetailsRequest("FSC123456789012", Eta));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var recorded = await response.Content.ReadFromJsonAsync<ShipmentResponse>();
        Assert.Equal("FSC123456789012", recorded!.TrackingNumber);
        Assert.Equal(Eta, recorded.EstimatedDeliveryDate);

        // The lookup is open (no key), like before.
        var fetched = await fixture.CreateClient().GetFromJsonAsync<ShipmentResponse>($"/v1/shipments/{shipment.OrderId}");
        Assert.Equal(shipment.Id, fetched!.Id);
        Assert.Equal("FSC123456789012", fetched.TrackingNumber);
        Assert.Equal(Eta, fetched.EstimatedDeliveryDate);
    }

    [Fact]
    public async Task RecordingTheSameDetailsTwice_IsANoOp_ThatLeavesTheRowVersionUnchanged()
    {
        var client = fixture.CreateInternalClient();
        var shipment = await CreateShipmentAsync(client);
        var request = new RecordCarrierDetailsRequest("FSC222222222222", Eta);

        var first = await client.PutAsJsonAsync($"/v1/shipments/{shipment.Id}/carrier-details", request);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var rowVersionAfterFirst = await RowVersionAsync(shipment.Id);

        var second = await client.PutAsJsonAsync($"/v1/shipments/{shipment.Id}/carrier-details", request);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var replayed = await second.Content.ReadFromJsonAsync<ShipmentResponse>();
        Assert.Equal("FSC222222222222", replayed!.TrackingNumber);

        Assert.Equal(rowVersionAfterFirst, await RowVersionAsync(shipment.Id));
        await fixture.WithDbContextAsync(async db =>
            Assert.Equal(1, await db.Shipments.CountAsync(s => s.OrderId == shipment.OrderId)));
    }

    [Fact]
    public async Task WithoutInternalApiKey_Returns401ProblemDetails()
    {
        var shipment = await CreateShipmentAsync(fixture.CreateInternalClient());

        var response = await fixture.CreateClient().PutAsJsonAsync(
            $"/v1/shipments/{shipment.Id}/carrier-details",
            new RecordCarrierDetailsRequest("FSC333333333333", Eta));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var fetched = await fixture.CreateClient().GetFromJsonAsync<ShipmentResponse>($"/v1/shipments/{shipment.OrderId}");
        Assert.Null(fetched!.TrackingNumber);
    }

    [Fact]
    public async Task UnknownShipment_Returns404()
    {
        var response = await fixture.CreateInternalClient().PutAsJsonAsync(
            $"/v1/shipments/{Guid.NewGuid()}/carrier-details",
            new RecordCarrierDetailsRequest("FSC444444444444", Eta));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task MissingTrackingNumber_Returns400ValidationProblem()
    {
        var client = fixture.CreateInternalClient();
        var shipment = await CreateShipmentAsync(client);

        var response = await client.PutAsJsonAsync(
            $"/v1/shipments/{shipment.Id}/carrier-details",
            new RecordCarrierDetailsRequest("", Eta));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ConcurrentCarrierDetailUpdates_SecondWriterThrows_AndFirstWritersChangeWins()
    {
        // Same pattern as Orders.Api's OrderConcurrencyTests: two scopes load the shipment, one
        // commits, the other still holds the old RowVersion and must be rejected (Program.cs
        // maps the exception to 409) rather than silently overwriting.
        var shipment = await CreateShipmentAsync(fixture.CreateInternalClient());

        using var scopeA = fixture.Services.CreateScope();
        using var scopeB = fixture.Services.CreateScope();
        var dbA = scopeA.ServiceProvider.GetRequiredService<ShippingDbContext>();
        var dbB = scopeB.ServiceProvider.GetRequiredService<ShippingDbContext>();
        var shipmentA = await dbA.Shipments.SingleAsync(s => s.Id == shipment.Id);
        var shipmentB = await dbB.Shipments.SingleAsync(s => s.Id == shipment.Id);

        shipmentA.RecordCarrierDetails("FSC-A", Eta);
        await dbA.SaveChangesAsync();

        shipmentB.RecordCarrierDetails("FSC-B", Eta);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => dbB.SaveChangesAsync());

        var fetched = await fixture.CreateClient().GetFromJsonAsync<ShipmentResponse>($"/v1/shipments/{shipment.OrderId}");
        Assert.Equal("FSC-A", fetched!.TrackingNumber);
    }

    private static async Task<ShipmentResponse> CreateShipmentAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync(
            "/v1/shipments",
            new CreateShipmentRequest(Guid.NewGuid(), "Ada Lovelace", "1 Analytical Engine Way"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ShipmentResponse>())!;
    }

    private Task<byte[]> RowVersionAsync(Guid shipmentId) =>
        fixture.WithDbContextAsync(async db =>
            (await db.Shipments.AsNoTracking().SingleAsync(s => s.Id == shipmentId)).RowVersion);
}
