using Integration.EventBus.Events;

namespace OrderFulfillment.Orchestrator.Saga;

/// <summary>
/// The saga's input, built from <see cref="OrderPlaced"/> by the starter. Everything the commands
/// need travels in it, because the orchestrator does no I/O of its own.
/// <para>
/// **Never the payment token** (Milestone 4b). The input and every activity input and output are
/// stored in the task hub's history, so the token stays in OrdersDb and Workers.Payment fetches it
/// just in time (GET /v1/internal/orders/{id}/payment-method). OrderPlaced no longer carries it
/// either; an old one that does is ignored here. The shipping name and address are still in the
/// history (personal data, lower sensitivity); purging finished instances limits how long
/// (<see cref="SagaHistoryPurge"/>).
/// </para>
/// </summary>
/// <param name="OrderedAtUtc">Added in Milestone 7b, for the ERP record's order date: OrderPlaced's
/// OrderedAtUtc, or its OccurredAtUtc for an event published before 7b (the same moment for an
/// order that wasn't held for review). Null in the input of an instance started before 7b; the
/// saga then uses its own start time (<see cref="OrderFulfillmentSaga"/>).</param>
public sealed record FulfillmentInput(
    Guid OrderId,
    string CustomerId,
    decimal TotalAmount,
    IReadOnlyList<FulfillmentLine> Lines,
    string? RecipientName,
    string? ShippingAddress,
    SagaTimeouts Timeouts,
    DateTimeOffset? OrderedAtUtc = null)
{
    /// <summary>False only for an OrderPlaced produced before Milestone 3a added these fields.</summary>
    public bool HasShippingDetails => !string.IsNullOrEmpty(RecipientName) && !string.IsNullOrEmpty(ShippingAddress);

    public static FulfillmentInput From(OrderPlaced order, SagaTimeouts timeouts) => new(
        order.OrderId,
        order.CustomerId,
        order.TotalAmount,
        order.Items.Select(item => new FulfillmentLine(item.ProductId, item.Quantity, item.UnitPrice)).ToList(),
        order.RecipientName,
        order.ShippingAddress,
        timeouts,
        order.OrderedAtUtc ?? order.OccurredAtUtc);
}

/// <param name="UnitPrice">Added in Milestone 7b, for the ERP command's lines. Null in the input of
/// an instance started before 7b.</param>
public sealed record FulfillmentLine(Guid ProductId, int Quantity, decimal? UnitPrice = null);

/// <summary>
/// How long the saga waits for each reply. Part of the input, not read from configuration inside
/// the orchestrator, so a replay always sees the values the instance started with (an
/// orchestrator must be deterministic). The starter fills them from <see cref="FulfillmentOptions"/>.
/// </summary>
/// <param name="Step">For ReserveInventory, ChargePayment and ArrangeShipment, unless overridden.</param>
/// <param name="Compensation">For ReleaseInventory, RefundPayment and CancelShipment.</param>
/// <param name="Inventory">Added in Milestone 4b: ReserveInventory's own timeout, if set.</param>
/// <param name="Payment">Added in Milestone 4b: ChargePayment's own timeout, if set.</param>
/// <param name="Shipment">Added in Milestone 4b: ArrangeShipment's own timeout, if set.</param>
/// <remarks>
/// A step's timeout is also its forward command's message time-to-live (Milestone 4b), so a
/// command the saga has stopped waiting for expires instead of being acted on. The per-step values
/// are nullable so the input of an instance started before they existed still deserializes.
/// </remarks>
public sealed record SagaTimeouts(
    TimeSpan Step,
    TimeSpan Compensation,
    TimeSpan? Inventory = null,
    TimeSpan? Payment = null,
    TimeSpan? Shipment = null)
{
    public TimeSpan ForInventory => Inventory ?? Step;

    public TimeSpan ForPayment => Payment ?? Step;

    public TimeSpan ForShipment => Shipment ?? Step;
}

/// <summary>What the orchestration returns (its output in the task hub).</summary>
/// <param name="Status">The order status the saga ended on: Completed, Compensated or Failed.</param>
public sealed record FulfillmentOutcome(string Status, string? Reason, string? TrackingNumber = null, bool CompensationFailed = false);
