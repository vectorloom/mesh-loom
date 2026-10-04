using System.Net;
using System.Net.Http.Json;
using Shipping.Contracts;
using Shipping.Domain;

namespace Shipping.Api.Tests;

/// <summary>
/// POST /v1/shipments/by-order/{orderId}/cancel (Milestone 4b): compensation keyed by OrderId that
/// leaves a tombstone, so a create arriving after the order was compensated (a stuck or
/// resubmitted ArrangeShipment) returns the cancelled record instead of a new shipment. Both
/// orderings, and the two racing, against a real SQL Server.
/// </summary>
[Collection(ShippingApiCollection.Name)]
public class ShipmentCancellationTests(ShippingApiFixture fixture)
{
    [Fact]
    public async Task CancelBeforeAnyShipment_RecordsATombstone_AndALaterCreateReturnsIt()
    {
        var orderId = Guid.NewGuid();
        var client = fixture.CreateInternalClient();

        var cancelled = await CancelAsync(client, orderId);
        Assert.False(cancelled.ShipmentExisted);
        Assert.Equal("Cancelled", cancelled.Shipment.Status);

        var create = await (await client.PostAsJsonAsync("/v1/shipments", new CreateShipmentRequest(orderId, "Ada", "1 Way")))
            .Content.ReadFromJsonAsync<ShipmentResponse>();

        Assert.Equal(cancelled.Shipment.Id, create!.Id);
        Assert.Equal("Cancelled", create.Status);
        Assert.Equal(1, await CountAsync(orderId));
    }

    [Fact]
    public async Task CancelAfterAShipment_CancelsIt_AndReportsThatItExisted()
    {
        var orderId = Guid.NewGuid();
        var client = fixture.CreateInternalClient();
        var created = await (await client.PostAsJsonAsync("/v1/shipments", new CreateShipmentRequest(orderId, "Ada", "1 Way")))
            .Content.ReadFromJsonAsync<ShipmentResponse>();

        var cancelled = await CancelAsync(client, orderId);

        Assert.True(cancelled.ShipmentExisted);
        Assert.Equal(created!.Id, cancelled.Shipment.Id);
        Assert.Equal("Cancelled", cancelled.Shipment.Status);
        var again = await (await client.PostAsJsonAsync("/v1/shipments", new CreateShipmentRequest(orderId, "Ada", "1 Way")))
            .Content.ReadFromJsonAsync<ShipmentResponse>();
        Assert.Equal("Cancelled", again!.Status);
    }

    [Fact]
    public async Task CancelTwice_IsIdempotent()
    {
        var orderId = Guid.NewGuid();
        var client = fixture.CreateInternalClient();

        var first = await CancelAsync(client, orderId);
        var second = await CancelAsync(client, orderId);

        Assert.Equal(first.Shipment.Id, second.Shipment.Id);
        Assert.Equal(1, await CountAsync(orderId));
    }

    [Fact]
    public async Task CreateAndCancelRacing_ResolveToOneWinner_AndEveryOrderEndsCancelled()
    {
        var client = fixture.CreateInternalClient();
        var orderIds = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToList();

        var responses = await Task.WhenAll(orderIds.SelectMany(orderId => new[]
        {
            client.PostAsJsonAsync("/v1/shipments", new CreateShipmentRequest(orderId, "Ada", "1 Way")),
            client.PostAsync($"/v1/shipments/by-order/{orderId}/cancel", content: null),
        }));
        Assert.All(responses, r => Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, r.StatusCode.ToString()));

        // A 409 is retried, as the saga's worker would.
        foreach (var orderId in orderIds)
        {
            await CancelAsync(client, orderId);
        }

        var shipments = await fixture.WithDbContextAsync(db => Task.FromResult(
            db.Shipments.Where(s => orderIds.Contains(s.OrderId)).ToList()));
        Assert.Equal(orderIds.Count, shipments.Count);
        Assert.All(shipments, s => Assert.Equal(ShipmentStatus.Cancelled, s.Status));
    }

    [Fact]
    public async Task Cancel_WithoutInternalApiKey_Is401_AndRecordsNothing()
    {
        var orderId = Guid.NewGuid();

        var response = await fixture.CreateClient().PostAsync($"/v1/shipments/by-order/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, await CountAsync(orderId));
    }

    private static async Task<CancelShipmentResponse> CancelAsync(HttpClient client, Guid orderId)
    {
        var response = await client.PostAsync($"/v1/shipments/by-order/{orderId}/cancel", content: null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CancelShipmentResponse>())!;
    }

    private Task<int> CountAsync(Guid orderId) =>
        fixture.WithDbContextAsync(db => Task.FromResult(db.Shipments.Count(s => s.OrderId == orderId)));
}
