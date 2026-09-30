namespace Orders.Contracts;

/// <param name="PaymentMethodToken">A payment-gateway reference (like a Stripe payment-method
/// id), never raw card data. Stored on the order and forwarded on OrderPlaced for the payment
/// worker, but never returned in an <see cref="OrderResponse"/>.</param>
public record CreateOrderRequest(
    string CustomerId,
    IReadOnlyList<CreateOrderLineItemRequest> Items,
    string PaymentMethodToken,
    ShippingDetails Shipping);

public record CreateOrderLineItemRequest(Guid ProductId, int Quantity, decimal UnitPrice);

public record ShippingDetails(string RecipientName, string Address);
