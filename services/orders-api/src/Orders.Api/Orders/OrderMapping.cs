using Orders.Contracts;
using Orders.Domain;
using Processing.Rules;

namespace Orders.Api.Orders;

public static class OrderMapping
{
    /// <summary>Order.PaymentMethodToken is intentionally never mapped onto the response.</summary>
    public static OrderResponse ToResponse(Order order) => new(
        order.Id,
        order.CustomerId,
        order.Status.ToString(),
        order.TotalAmount,
        order.CreatedAt,
        order.Lines.Select(l => new OrderLineItemResponse(l.ProductId, l.Quantity, l.UnitPrice)).ToList(),
        order.RecipientName is null || order.ShippingAddress is null
            ? null
            : new ShippingDetails(order.RecipientName, order.ShippingAddress),
        order.TrackingNumber,
        StatusReasonText(order.StatusReasonCode));

    /// <summary>
    /// The customer-safe text for each <see cref="OrderStatusReasonCodes"/> code (Milestone 5).
    /// Owned here, not by the callers that set the code, so no internal detail (a gateway's decline
    /// text, an exception) can reach a customer through OrderResponse.StatusReason.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> StatusReasonTexts = new Dictionary<string, string>
    {
        [OrderStatusReasonCodes.InsufficientStock] = "Some items in your order are out of stock.",
        [OrderStatusReasonCodes.PaymentDeclined] = "Your payment was declined.",
        [OrderStatusReasonCodes.ShippingUnavailable] = "We couldn't arrange shipping for your order.",
        [OrderStatusReasonCodes.TimedOut] = "We couldn't process your order in time.",
        [OrderStatusReasonCodes.ProcessingError] = "Something went wrong while processing your order.",
        [OrderStatusReasonCodes.ReviewRejected] = "Your order didn't pass our review.",
    };

    public static string? StatusReasonText(string? code) =>
        code is not null && StatusReasonTexts.TryGetValue(code, out var text) ? text : null;

    /// <summary>Maps to the shared rule's plain input record here, in Orders.Api, because
    /// Processing.Rules is a shared project and must not see Orders.Domain.</summary>
    public static FraudCheckInput ToFraudCheckInput(this Order order, bool isFirstOrder) =>
        new(order.TotalAmount, isFirstOrder);
}
