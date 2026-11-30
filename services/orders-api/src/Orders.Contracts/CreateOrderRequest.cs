namespace Orders.Contracts;

/// <param name="Items">At most 50 lines (Milestone 6b).</param>
/// <param name="PaymentMethodToken">A payment-gateway reference (like a Stripe payment-method
/// id), never raw card data. Stored on the order and forwarded on OrderPlaced for the payment
/// worker, but never returned in an <see cref="OrderResponse"/>.</param>
public record CreateOrderRequest(
    string CustomerId,
    IReadOnlyList<CreateOrderLineItemRequest> Items,
    string PaymentMethodToken,
    ShippingDetails Shipping);

/// <param name="UnitPrice">The price shown to the customer; must match the current price or the
/// order is refused. Since Milestone 6b Orders.Api reads every product's current price from
/// Inventory.Api and compares it exactly (decimal equality, so 10 and 10.00 match but 9.999
/// doesn't): any difference is a 409 (<see cref="OrderProblemTypes.PriceChanged"/>) and nothing is
/// placed. The order's prices and total are Inventory.Api's.</param>
public record CreateOrderLineItemRequest(Guid ProductId, int Quantity, decimal UnitPrice);

public record ShippingDetails(string RecipientName, string Address);
