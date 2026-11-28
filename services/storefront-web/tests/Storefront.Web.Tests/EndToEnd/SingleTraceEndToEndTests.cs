using System.Diagnostics;
using MeshLoom.Testing;

namespace Storefront.Web.Tests.EndToEnd;

/// <summary>
/// Milestone 6, the proof: one order is one trace, from the Storefront's checkout to its last
/// status update, across every service it touches. The test sends the checkout with a traceparent
/// it generated (so it knows the TraceId), waits for the order to finish, then reads that trace
/// from the trace store, Seq (docs/architecture.md section 2d).
/// </summary>
public sealed partial class StorefrontEndToEndTests
{
    /// <summary>Every service an order that completes passes through. LegacyErp.Adapter and
    /// Workers.Notification aren't here: nothing in the order flow calls the adapter, and the Event
    /// Grid leg is checked separately (best effort, see <see cref="ReportEventGridLeg"/>).</summary>
    private static readonly string[] CompletedOrderServices =
    [
        "Storefront.Web", "Orders.Api", "OrderFulfillment.Orchestrator",
        "Workers.Inventory", "Workers.Payment", "Workers.Shipping",
        "Inventory.Api", "FakePaymentGateway", "Shipping.Api", "FakeShippingCarrier",
    ];

    /// <summary>The saga's spans: the trigger, the orchestration, every step's activity, the reply relay.</summary>
    private static readonly string[] SagaSpans =
    [
        "function StartFulfillment", "orchestration:OrderFulfillmentOrchestrator",
        "activity:SendReserveInventory", "activity:SendChargePayment", "activity:SendArrangeShipment",
        "activity:UpdateOrderStatus", "function RelayFulfillmentReply",
    ];

    private static readonly TimeSpan TraceArrival = TimeSpan.FromSeconds(90);

    [E2EFact]
    public async Task AnOrder_IsOneTrace_FromCheckoutToItsLastStatusUpdate_AndACompensationStaysInItsOwnTrace()
    {
        using var customer = new BrowserSession();
        await customer.RegisterAsync();
        using var seq = await SeqTraceStore.SignInAsync();
        var internalKey = E2ESecrets.Get("INTERNAL_API_KEY");

        // 1. A normal order, checked out under a trace of the test's own.
        var cheap = (await InStockAsync()).Last(p => p.Price <= 100m && p.Stock >= 5);
        await customer.AddToCartAsync(cheap.Id, 1);
        var (trace, testSpan) = NewTraceParent();
        var orderId = await customer.CheckoutAsync($"00-{trace}-{testSpan}-01");
        Assert.Equal("Completed", (await customer.WaitForOrderAsync(orderId, Terminal)).GetProperty("status").GetString());
        output.WriteLine($"Completed order {orderId}: trace {trace} (dashboard /traces/detail/{trace}).");

        var events = await seq.WaitForAsync(
            $"@TraceId = '{trace}'",
            e => CompletedOrderServices.All(s => e.Any(x => x.IsSpan && x.Service == s))
                && SagaSpans.All(n => e.Any(x => x.IsSpan && x.Name == n))
                && Statuses(e).IsSupersetOf(["InventoryReserved", "PaymentCharged", "Shipped", "Completed"])
                && TraceShape.IsWhole(e, testSpan.ToHexString()),
            TraceArrival);
        var spans = events.Where(e => e.IsSpan).ToList();

        Assert.All(CompletedOrderServices, service => Assert.True(spans.Any(s => s.Service == service), $"No span from {service} in trace {trace}."));
        Assert.All(SagaSpans, name => Assert.True(spans.Any(s => s.Name == name), $"No '{name}' span in trace {trace}."));
        Assert.Superset(new HashSet<string> { "InventoryReserved", "PaymentCharged", "Shipped", "Completed" }, Statuses(events));
        AssertNoOrphans(spans, testSpan);
        await AssertTheOrdersWorkIsInOneTraceAsync(seq, orderId, trace);
        await AssertLogsFromEveryServiceAsync(seq, trace, orderId);
        AssertNoSecrets(events, "pm_test_visa", internalKey);
        ReportEventGridLeg(spans);

        // 2. The same, now returning, customer orders over 5000: declined, compensated. The
        // compensation (the release, at the worker and at Inventory.Api) is in that order's trace.
        foreach (var (product, quantity) in await LinesTotallingOverAsync(5000m))
        {
            await customer.AddToCartAsync(product.Id, quantity);
        }

        var (bigTrace, bigTestSpan) = NewTraceParent();
        var bigOrderId = await customer.CheckoutAsync($"00-{bigTrace}-{bigTestSpan}-01");
        Assert.Equal("Compensated", (await customer.WaitForOrderAsync(bigOrderId, Terminal)).GetProperty("status").GetString());
        output.WriteLine($"Compensated order {bigOrderId}: trace {bigTrace}.");

        string[] compensationSpans = ["activity:SendChargePayment", "activity:SendReleaseInventory", "POST /v1/reservations/by-order/{orderId:guid}/release"];
        var compensation = await seq.WaitForAsync(
            $"@TraceId = '{bigTrace}'",
            e => compensationSpans.All(n => e.Any(x => x.IsSpan && x.Name == n))
                && Statuses(e).Contains("Compensated")
                && TraceShape.IsWhole(e, bigTestSpan.ToHexString()),
            TraceArrival);
        var compensationSpanList = compensation.Where(e => e.IsSpan).ToList();
        Assert.All(compensationSpans, name => Assert.True(compensationSpanList.Any(s => s.Name == name), $"No '{name}' span in the compensated order's trace {bigTrace}."));
        Assert.Contains(compensationSpanList, s => s.Service == "Workers.Payment");
        Assert.Contains(compensationSpanList, s => s.Service == "Workers.Inventory" && s.Name == "inventory-queue process" && s.Attributes.GetValueOrDefault("order.id") == bigOrderId.ToString());
        Assert.Contains("Compensated", Statuses(compensation));
        AssertNoOrphans(compensationSpanList, bigTestSpan);
        await AssertTheOrdersWorkIsInOneTraceAsync(seq, bigOrderId, bigTrace);
        AssertNoSecrets(compensation, "pm_test_visa", internalKey);
    }

    private static (ActivityTraceId Trace, ActivitySpanId Span) NewTraceParent() => (ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom());

    /// <summary>The statuses the saga set in this trace (its UpdateOrderStatus activity spans carry order.status).</summary>
    private static HashSet<string> Statuses(IEnumerable<SeqEvent> events) =>
        events.Where(e => e.IsSpan && e.Name == "function UpdateOrderStatus")
            .Select(e => e.Attributes.GetValueOrDefault("order.status"))
            .OfType<string>()
            .ToHashSet();

    /// <summary>Every span's parent is in the trace, except the root's, which is the test's own span.</summary>
    private static void AssertNoOrphans(List<SeqEvent> spans, ActivitySpanId testSpan)
    {
        var orphans = TraceShape.Orphans(spans, testSpan.ToHexString());
        Assert.True(orphans.Count == 0, "Spans whose parent is missing from the trace: " + string.Join("; ", orphans.Select(o => $"{o.Service} '{o.Name}' (parent {o.ParentId ?? "none"})")));
        Assert.Contains(spans, s => s.ParentId == testSpan.ToHexString());
    }

    /// <summary>Every span tagged with this order that isn't in its trace is a read (the status
    /// page's polling, which starts traces of its own): the order's work is all in one trace.</summary>
    private static async Task AssertTheOrdersWorkIsInOneTraceAsync(SeqTraceStore seq, Guid orderId, ActivityTraceId trace)
    {
        var tagged = (await seq.QueryAsync($"order.id = '{orderId}'")).Where(e => e.IsSpan).ToList();
        Assert.Contains(tagged, s => s.TraceId == trace.ToHexString());
        var elsewhere = tagged.Where(s => s.TraceId != trace.ToHexString()).ToList();
        Assert.True(
            elsewhere.All(s => s.Attributes.GetValueOrDefault("http.request.method") == "GET"),
            "Work for the order outside its trace: " + string.Join("; ", elsewhere.Where(s => s.Attributes.GetValueOrDefault("http.request.method") != "GET").Select(s => $"{s.Service} '{s.Name}' in {s.TraceId}")));
    }

    /// <summary>Seq's log search finds the order's log lines from every service it went through,
    /// by TraceId and by OrderId alike.</summary>
    private static async Task AssertLogsFromEveryServiceAsync(SeqTraceStore seq, ActivityTraceId trace, Guid orderId)
    {
        var byTrace = (await seq.WaitForAsync(
            $"@TraceId = '{trace}'",
            e => CompletedOrderServices.All(s => e.Any(x => !x.IsSpan && x.Service == s)),
            TraceArrival)).Where(e => !e.IsSpan).ToList();
        Assert.All(CompletedOrderServices, service => Assert.True(byTrace.Any(l => l.Service == service), $"No log line from {service} with TraceId {trace}."));

        var byOrder = (await seq.QueryAsync($"OrderId = '{orderId}'")).Where(e => !e.IsSpan).ToList();
        Assert.All(CompletedOrderServices, service => Assert.True(byOrder.Any(l => l.Service == service), $"No log line from {service} with OrderId {orderId}."));
    }

    private static void AssertNoSecrets(IEnumerable<SeqEvent> events, params string[] secrets)
    {
        foreach (var e in events)
        {
            foreach (var secret in secrets)
            {
                Assert.False(e.Text.Contains(secret, StringComparison.Ordinal), $"{(e.IsSpan ? "Span" : "Log line")} '{e.Name}' from {e.Service} carries a secret.");
            }
        }
    }

    /// <summary>The Event Grid leg (outbox publish, then Workers.Notification) is best effort: the
    /// emulator keeps the traceparent extension (section 2b), but loses events on a restart, so it
    /// is reported here and never fails the test.</summary>
    private void ReportEventGridLeg(List<SeqEvent> spans)
    {
        var published = spans.Any(s => s.Service == "Orders.Api" && s.Name == "order-events publish");
        var notified = spans.Any(s => s.Service == "Workers.Notification");
        output.WriteLine(published && notified
            ? "Event Grid leg: in the trace (Orders.Api publish, Workers.Notification process)."
            : $"Event Grid leg: dropped by emulator, see docs/architecture.md section 2b (publish span: {published}, notification span: {notified}).");
    }
}
