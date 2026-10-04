using MeshLoom.Testing;

namespace OrderFulfillment.Tests.EndToEnd;

/// <summary>
/// The saga end to end against the running compose stack (MESHLOOM_E2E=1): Orders.Api, the
/// orchestrator, the three workers and the Enterprise Systems APIs, over the Service Bus
/// emulator. Includes the automated compensation test docs/coding-standards.md requires: a
/// declined payment releases the inventory reservation and the order ends Compensated.
/// <para>
/// Each test uses a fresh customer and asserts on its own order's effects (that order's
/// reservation and its lines, its charges, its shipment), never on a product's global stock
/// level, which any other order can move. Products are still picked by their current stock,
/// because an order needs stock to reserve.
/// </para>
/// </summary>
[Collection(EndToEndCollection.Name)]
[Trait("Category", "E2E")]
public sealed class FulfillmentSagaEndToEndTests : IDisposable
{
    // Inventory.Contracts' ReservationOutcome and FakePaymentGateway.Contracts' ChargeStatus, which
    // the APIs write as numbers.
    private const int ReservedOutcome = 0;
    private const int ReleasedOutcome = 2;
    private const int ApprovedCharge = 0;
    private const int DeclinedCharge = 1;

    private readonly ComposeStack _stack = new();

    [E2EFact]
    public async Task DeclinedPayment_ReleasesTheReservation_AndEndsCompensated()
    {
        await _stack.AuthenticateAsync();
        var products = await _stack.ProductsAsync();

        // FakePaymentGateway always declines amounts over 5000, and only a returning customer's
        // order that large gets past the fraud check (a first order over 1000 is held for review).
        var expensive = products.First(p => p.Price * p.Stock > 5000m && p.Price <= 1000m);
        var quantity = (int)Math.Floor(5000m / expensive.Price) + 1;
        var cheap = products.Last(p => p.Id != expensive.Id);
        var customer = $"e2e-compensation-{Guid.NewGuid():N}";

        var firstOrder = await _stack.PlaceOrderAsync(customer, cheap, 1);
        Assert.Equal("Completed", await _stack.WaitForStatusAsync(firstOrder, "Completed", "Compensated", "Failed"));

        var orderId = await _stack.PlaceOrderAsync(customer, expensive, quantity);

        Assert.Equal("Compensated", await _stack.WaitForStatusAsync(orderId, "Completed", "Compensated", "Failed"));

        // This order's reservation was made for its line and then released (its stock returned).
        var reservation = await _stack.ReservationAsync(orderId);
        Assert.NotNull(reservation);
        Assert.Equal(ReleasedOutcome, reservation!.Value.GetProperty("outcome").GetInt32());
        var line = Assert.Single(reservation.Value.GetProperty("lines").EnumerateArray());
        Assert.Equal(expensive.Id, line.GetProperty("productId").GetGuid());
        Assert.Equal(quantity, line.GetProperty("quantity").GetInt32());

        // Its charge was declined, and nothing was ever approved.
        var charges = await _stack.ChargesAsync(orderId);
        Assert.Contains(charges, c => c.GetProperty("status").GetInt32() == DeclinedCharge);
        Assert.DoesNotContain(charges, c => c.GetProperty("status").GetInt32() == ApprovedCharge);

        // Milestone 5: the order explains itself in customer-safe words, not the gateway's.
        Assert.Equal("Your payment was declined.", (await _stack.OrderAsync(orderId)).GetProperty("statusReason").GetString());
    }

    [E2EFact]
    public async Task NormalOrder_EndsCompleted_WithATrackingNumber()
    {
        await _stack.AuthenticateAsync();
        var product = (await _stack.ProductsAsync()).Last(p => p.Price <= 100m && p.Stock >= 2);

        var orderId = await _stack.PlaceOrderAsync($"e2e-happy-{Guid.NewGuid():N}", product, 2);

        Assert.Equal("Completed", await _stack.WaitForStatusAsync(orderId, "Completed", "Compensated", "Failed"));

        // This order's own effects: its stock held, one approved charge for its total, a shipment.
        var reservation = await _stack.ReservationAsync(orderId);
        Assert.NotNull(reservation);
        Assert.Equal(ReservedOutcome, reservation!.Value.GetProperty("outcome").GetInt32());
        var line = Assert.Single(reservation.Value.GetProperty("lines").EnumerateArray());
        Assert.Equal(product.Id, line.GetProperty("productId").GetGuid());
        Assert.Equal(2, line.GetProperty("quantity").GetInt32());

        var charge = Assert.Single(await _stack.ChargesAsync(orderId));
        Assert.Equal(ApprovedCharge, charge.GetProperty("status").GetInt32());
        Assert.Equal(product.Price * 2, charge.GetProperty("amount").GetDecimal());

        var shipment = await _stack.ShipmentAsync(orderId);
        var trackingNumber = shipment.GetProperty("trackingNumber").GetString();
        Assert.StartsWith("FSC", trackingNumber);

        // Milestone 5: the saga recorded it on the order too, for the Storefront.
        Assert.Equal(trackingNumber, (await _stack.OrderAsync(orderId)).GetProperty("trackingNumber").GetString());
    }

    public void Dispose() => _stack.Dispose();
}
