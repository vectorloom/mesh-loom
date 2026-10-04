namespace OrderFulfillment.Tests.EndToEnd;

/// <summary>
/// The saga end to end against the running compose stack (MESHLOOM_E2E=1): Orders.Api, the
/// orchestrator, the three workers and the Enterprise Systems APIs, over the Service Bus
/// emulator. Includes the automated compensation test docs/coding-standards.md requires: a
/// declined payment releases the inventory reservation and the order ends Compensated.
/// <para>
/// One class, so its tests run one after another, and each uses its own product, so neither
/// sees the other's stock changes. Another client ordering the same product at the same moment
/// would still upset the stock assertion; the stack is assumed to be quiet.
/// </para>
/// </summary>
[Collection(EndToEndCollection.Name)]
[Trait("Category", "E2E")]
public sealed class FulfillmentSagaEndToEndTests : IDisposable
{
    private const int ReleasedOutcome = 2;

    private readonly ComposeStack _stack = new();

    [E2EFact]
    public async Task DeclinedPayment_ReleasesTheReservation_RestoresStock_AndEndsCompensated()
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

        var stockBefore = await _stack.StockAsync(expensive.Id);
        var orderId = await _stack.PlaceOrderAsync(customer, expensive, quantity);

        Assert.Equal("Compensated", await _stack.WaitForStatusAsync(orderId, "Completed", "Compensated", "Failed"));

        // The reservation was made and then released (Inventory.Contracts' ReservationOutcome,
        // which Inventory.Api writes as its number: Released = 2), and the stock is back.
        var reservation = await _stack.ReservationAsync(orderId);
        Assert.NotNull(reservation);
        Assert.Equal(ReleasedOutcome, reservation!.Value.GetProperty("outcome").GetInt32());
        Assert.Equal(stockBefore, await _stack.StockAsync(expensive.Id));
    }

    [E2EFact]
    public async Task NormalOrder_EndsCompleted_WithATrackingNumber()
    {
        await _stack.AuthenticateAsync();
        var product = (await _stack.ProductsAsync()).Last(p => p.Price <= 100m && p.Stock >= 2);
        var stockBefore = await _stack.StockAsync(product.Id);

        var orderId = await _stack.PlaceOrderAsync($"e2e-happy-{Guid.NewGuid():N}", product, 2);

        Assert.Equal("Completed", await _stack.WaitForStatusAsync(orderId, "Completed", "Compensated", "Failed"));
        var shipment = await _stack.ShipmentAsync(orderId);
        Assert.StartsWith("FSC", shipment.GetProperty("trackingNumber").GetString());
        Assert.Equal(stockBefore - 2, await _stack.StockAsync(product.Id));
    }

    public void Dispose() => _stack.Dispose();
}
