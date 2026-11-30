using System.Net;
using System.Net.Http.Json;
using BuildingBlocks.Observability;
using MeshLoom.Testing;
using Orders.Contracts;

namespace Orders.Api.Tests;

/// <summary>orders.placed (Milestone 6): one per accepted order, tagged with whether the fraud
/// check held it for review (and, since Milestone 7, the FraudCheck flag's state: enabled by
/// default), and nothing for a request that is rejected.</summary>
[Collection(OrdersApiCollection.Name)]
public class OrdersPlacedMetricTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task EachAcceptedOrder_IsCounted_WithRequiresReview()
    {
        using var metrics = new MetricCapture(BusinessMetrics.MeterName);
        var client = await fixture.CreateAuthorizedClientAsync();

        var normal = await client.PostAsJsonAsync("/v1/orders", Order(unitPrice: 5m));
        var flagged = await client.PostAsJsonAsync("/v1/orders", Order(unitPrice: 1500m));
        var invalid = await client.PostAsJsonAsync("/v1/orders", Order(unitPrice: 5m) with { Items = [] });

        Assert.Equal(HttpStatusCode.Created, normal.StatusCode);
        Assert.Equal("PendingReview", (await flagged.Content.ReadFromJsonAsync<OrderResponse>())!.Status);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var placed = metrics.Measurements.Where(m => m.Name == BusinessMetrics.OrdersPlacedName).ToList();
        Assert.Contains((BusinessMetrics.OrdersPlacedName, 1.0, "requires_review=False,fraud_check=enabled"), placed);
        Assert.Contains((BusinessMetrics.OrdersPlacedName, 1.0, "requires_review=True,fraud_check=enabled"), placed);
        Assert.Equal(2, placed.Count);
    }

    private CreateOrderRequest Order(decimal unitPrice) => new(
        $"customer-{Guid.NewGuid():N}",
        [fixture.Inventory.Line(unitPrice, 1)],
        TestOrderData.PaymentMethodToken,
        TestOrderData.Shipping);
}
