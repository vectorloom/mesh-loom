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
    /// <summary>Every service an order that completes passes through. Since Milestone 7b that
    /// includes the ERP leg (Workers.Erp and LegacyErp.Adapter, after Completed). Workers.Notification
    /// isn't here: the Event Grid leg is checked separately (best effort, see
    /// <see cref="ReportEventGridLeg"/>).</summary>
    private static readonly string[] CompletedOrderServices =
    [
        "Storefront.Web", "Orders.Api", "OrderFulfillment.Orchestrator",
        "Workers.Inventory", "Workers.Payment", "Workers.Shipping",
        "Inventory.Api", "FakePaymentGateway", "Shipping.Api", "FakeShippingCarrier",
        "Workers.Erp", "LegacyErp.Adapter",
    ];

    /// <summary>The saga's spans: the trigger, the orchestration, every step's activity, the reply relay.</summary>
    private static readonly string[] SagaSpans =
    [
        "function StartFulfillment", "orchestration:OrderFulfillmentOrchestrator",
        "activity:SendReserveInventory", "activity:SendChargePayment", "activity:SendArrangeShipment",
        "activity:UpdateOrderStatus", "function RelayFulfillmentReply",
        "activity:SendSubmitOrderToErp",
    ];

    /// <summary>Milestone 7b: the ERP leg, each span with the service that must own it: the saga's
    /// send, Workers.Erp's consume of erp-queue, and the adapter's POST.</summary>
    private static readonly (string Service, string Span)[] ErpLegSpans =
    [
        ("OrderFulfillment.Orchestrator", "activity:SendSubmitOrderToErp"),
        ("Workers.Erp", "erp-queue process"),
        ("LegacyErp.Adapter", "POST /erp/SubmitOrderRecord"),
    ];

    private static readonly TimeSpan TraceArrival = TimeSpan.FromSeconds(90);

    /// <summary>Milestone 7: the gateway between the Storefront and Orders.Api. Not in
    /// <see cref="CompletedOrderServices"/>: it never knows the OrderId, so it has no log line with
    /// one; its place in the trace is checked by <see cref="AssertTheGatewayIsBetweenStorefrontAndOrdersApi"/>.</summary>
    private const string GatewayService = "Gateway";

    /// <summary>The start of every JWT Orders.Api issues (base64 of {"alg":"HS256",...}): no
    /// token may appear in any span or log line.</summary>
    private const string JwtMarker = "eyJhbGciOiJIUzI1NiIs";

    [E2EFact]
    public async Task AnOrder_IsOneTrace_FromCheckoutToItsLastStatusUpdate_AndACompensationStaysInItsOwnTrace()
    {
        using var customer = new BrowserSession();
        await customer.RegisterAsync();
        using var seq = await SeqTraceStore.SignInAsync();
        var internalKey = E2ESecrets.Get("INTERNAL_API_KEY");
        string[] secrets = ["pm_test_visa", internalKey, JwtMarker, E2ESecrets.Get("STOREFRONT_CLIENT_SECRET"), E2ESecrets.Get("ORDERS_PARTNER_SIGNING_KEY")];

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
                && ErpLegSpans.All(l => e.Any(x => x.IsSpan && x.Service == l.Service && x.Name == l.Span))
                && Statuses(e).IsSupersetOf(["InventoryReserved", "PaymentCharged", "Shipped", "Completed"])
                && e.Any(x => x.IsSpan && x.Service == GatewayService)
                && e.Any(x => !x.IsSpan && x.Service == GatewayService)
                && TraceShape.IsWhole(e, testSpan.ToHexString()),
            TraceArrival);
        var spans = events.Where(e => e.IsSpan).ToList();

        Assert.All(CompletedOrderServices, service => Assert.True(spans.Any(s => s.Service == service), $"No span from {service} in trace {trace}."));
        Assert.All(SagaSpans, name => Assert.True(spans.Any(s => s.Name == name), $"No '{name}' span in trace {trace}."));
        Assert.All(ErpLegSpans, leg => Assert.True(spans.Any(s => s.Service == leg.Service && s.Name == leg.Span), $"No '{leg.Span}' span from {leg.Service} in trace {trace}."));
        Assert.Contains(spans, s => s.Service == "Workers.Erp" && s.Name == "erp-queue process" && s.Attributes.GetValueOrDefault("order.id") == orderId.ToString());
        Assert.Superset(new HashSet<string> { "InventoryReserved", "PaymentCharged", "Shipped", "Completed" }, Statuses(events));
        AssertNoOrphans(spans, testSpan);
        AssertTheGatewayIsBetweenStorefrontAndOrdersApi(spans);
        await AssertTheOrdersWorkIsInOneTraceAsync(seq, orderId, trace);
        await AssertLogsFromEveryServiceAsync(seq, trace, orderId);

        // The scan covers the gateway's spans and its log lines too (they are in the trace).
        Assert.Contains(events, e => !e.IsSpan && e.Service == GatewayService);
        AssertNoSecrets(events, secrets);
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
        AssertNoSecrets(compensation, secrets);
    }

    /// <summary>
    /// Milestone 7: the order's POST went Storefront.Web -> Gateway -> Orders.Api in its one trace:
    /// the gateway's request span is a child of a Storefront.Web span, its proxy span a child of that,
    /// and Orders.Api's POST /v1/orders a child of the proxy span.
    /// </summary>
    private static void AssertTheGatewayIsBetweenStorefrontAndOrdersApi(List<SeqEvent> spans)
    {
        var byId = spans.Where(s => s.SpanId is not null).GroupBy(s => s.SpanId!).ToDictionary(g => g.Key, g => g.First());
        var ordersPost = spans.Where(s => s.Service == "Orders.Api" && s.Name.StartsWith("POST /v1/orders", StringComparison.Ordinal)).ToList();
        Assert.True(ordersPost.Count > 0, "No Orders.Api POST /v1/orders span in the trace.");

        var chains = ordersPost.Select(post =>
        {
            var proxy = post.ParentId is { } p ? byId.GetValueOrDefault(p) : null;
            var edge = proxy?.ParentId is { } e ? byId.GetValueOrDefault(e) : null;
            var caller = edge?.ParentId is { } c ? byId.GetValueOrDefault(c) : null;
            return (Proxy: proxy, Edge: edge, Caller: caller);
        }).ToList();

        Assert.True(
            chains.Any(c => c.Proxy?.Service == GatewayService && c.Edge?.Service == GatewayService && c.Caller?.Service == "Storefront.Web"),
            "Orders.Api's POST /v1/orders isn't under the gateway's spans under Storefront.Web: "
            + string.Join("; ", chains.Select(c => $"{c.Caller?.Service} '{c.Caller?.Name}' -> {c.Edge?.Service} '{c.Edge?.Name}' -> {c.Proxy?.Service} '{c.Proxy?.Name}'")));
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
