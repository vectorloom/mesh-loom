using System.Text.Json;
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

        // Milestone 7b: only Completed orders reach the ERP. The customer's first order did, which
        // shows the ERP leg is working; this one, given ample time to arrive, never does.
        await _stack.WaitForErpRecordAsync(firstOrder, ErpArrival);
        await Task.Delay(TimeSpan.FromSeconds(15));
        Assert.Null(await _stack.ErpRecordAsync(orderId));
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
        var order = await _stack.OrderAsync(orderId);
        Assert.Equal(trackingNumber, order.GetProperty("trackingNumber").GetString());

        // Milestone 7b: the ERP holds the order, mapped by Workers.Erp into its own terms
        // (docs/architecture.md section 20): exactly these five fields, nothing of ours.
        var record = await _stack.WaitForErpRecordAsync(orderId, ErpArrival);
        AssertIsTheErpRecordOf(record, order);
    }

    /// <summary>
    /// Milestone 7b: with the ERP down, the order still completes (the ERP can never delay or fail
    /// it), and the record lands once the adapter is back, through Workers.Erp's delayed
    /// redelivery (the first is after 30 s). The command waits in erp-queue, not in the saga.
    /// </summary>
    [E2EFact]
    public async Task WithTheErpDown_TheOrderStillCompletes_AndTheRecordLandsAfterARedelivery()
    {
        await _stack.AuthenticateAsync();
        var product = (await _stack.ProductsAsync()).Last(p => p.Price <= 100m && p.Stock >= 1);

        await ComposeControl.StopAsync(ErpAdapterContainer);
        Guid orderId;
        try
        {
            orderId = await _stack.PlaceOrderAsync($"e2e-erp-down-{Guid.NewGuid():N}", product, 1);
            Assert.Equal("Completed", await _stack.WaitForStatusAsync(orderId, "Completed", "Compensated", "Failed"));

            // Give Workers.Erp time to fail its first delivery while the adapter is down.
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await ComposeControl.StartAsync(ErpAdapterContainer);
        }

        var record = await _stack.WaitForErpRecordAsync(orderId, TimeSpan.FromMinutes(3));
        AssertIsTheErpRecordOf(record, await _stack.OrderAsync(orderId));
        Assert.Equal("Completed", await _stack.StatusAsync(orderId));
    }

    private const string ErpAdapterContainer = "mesh-loom-legacy-erp-adapter";

    /// <summary>The ERP record lands shortly after Completed (a queue hop and one POST).</summary>
    private static readonly TimeSpan ErpArrival = TimeSpan.FromSeconds(60);

    /// <summary>The mapping of section 20, checked against the order as Orders.Api reports it.</summary>
    private static void AssertIsTheErpRecordOf(JsonElement record, JsonElement order)
    {
        Assert.Equal(
            ["CUST_NM", "ORDR_DT", "ORDR_ID", "STAT_CD", "TOT_AMT"],
            record.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(order.GetProperty("orderId").GetGuid().ToString("D"), record.GetProperty("ORDR_ID").GetString());
        Assert.Equal("E2E Tester", record.GetProperty("CUST_NM").GetString());
        Assert.Equal(order.GetProperty("totalAmount").GetDecimal(), record.GetProperty("TOT_AMT").GetDecimal());
        Assert.Equal(
            order.GetProperty("createdAt").GetDateTimeOffset().UtcDateTime.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture),
            record.GetProperty("ORDR_DT").GetString());
        Assert.Equal("CMPL", record.GetProperty("STAT_CD").GetString());
        Assert.DoesNotContain("Secret Lane", record.GetRawText());
    }

    public void Dispose() => _stack.Dispose();
}
