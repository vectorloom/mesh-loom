namespace Integration.EventBus.Events;

/// <summary>
/// Published once an order is durably persisted as Pending. Two independent legs subscribe to
/// this: Service Bus (the order-placed-trigger queue that starts the fulfillment saga) and
/// Event Grid (notifications/analytics fan-out) — see docs/architecture.md section 2.
/// Per docs/coding-standards.md ("Event schema versioning"), only add new optional fields here;
/// a breaking change ships as OrderPlacedV2 instead of mutating this record in place.
/// </summary>
/// <param name="PaymentMethodToken">Unset since Milestone 4b (the field stays, optional): Orders.Api
/// keeps the token in OrdersDb and Workers.Payment fetches it just in time, so it's in no message,
/// outbox row or saga history. Added in Milestone 3a. A payment-gateway reference (like a
/// Stripe payment-method id) that the payment worker charges against — never raw card data. Still
/// treat it as sensitive: log only its masked form (last 4).</param>
/// <param name="RecipientName">Added in Milestone 3a, for the shipping worker.</param>
/// <param name="ShippingAddress">Added in Milestone 3a, for the shipping worker.</param>
/// <param name="RequiresReview">Added in Milestone 3b. True when a Processing.Rules fraud check
/// flagged the order (it was created as PendingReview): the Service Bus leg routes it nowhere, so
/// fulfillment doesn't start, while Event Grid still announces it ("received, under review").</param>
/// <param name="OrderedAtUtc">Added in Milestone 7b: when the order was placed (Orders.Api's
/// CreatedAt). Not the same as <paramref name="OccurredAtUtc"/>, the event's own time, which for
/// an order released from review is the approval. Null in an event published before 7b.</param>
public sealed record OrderPlaced(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid OrderId,
    string CustomerId,
    decimal TotalAmount,
    IReadOnlyList<OrderPlacedLineItem> Items,
    string? PaymentMethodToken = null,
    string? RecipientName = null,
    string? ShippingAddress = null,
    bool RequiresReview = false,
    DateTimeOffset? OrderedAtUtc = null) : IIntegrationEvent
{
    // The compiler-generated record ToString() would print PaymentMethodToken in full, so any
    // "{Event}" log line would leak it; print the masked form instead.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"EventId = {EventId}, OccurredAtUtc = {OccurredAtUtc}, OrderId = {OrderId}, ");
        builder.Append($"CustomerId = {CustomerId}, TotalAmount = {TotalAmount}, Items = {Items.Count} item(s), ");
        builder.Append($"PaymentMethodToken = {PaymentMethodTokenMasking.Mask(PaymentMethodToken)}, ");
        builder.Append($"RecipientName = {RecipientName}, ShippingAddress = {ShippingAddress}, ");
        builder.Append($"RequiresReview = {RequiresReview}, OrderedAtUtc = {OrderedAtUtc}");
        return true;
    }
}

public sealed record OrderPlacedLineItem(Guid ProductId, int Quantity, decimal UnitPrice);
