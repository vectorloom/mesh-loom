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
            : new ShippingDetails(order.RecipientName, order.ShippingAddress));

    /// <summary>Maps to the shared rule's plain input record here, in Orders.Api, because
    /// Processing.Rules is a shared project and must not see Orders.Domain.</summary>
    public static FraudCheckInput ToFraudCheckInput(this Order order, bool isFirstOrder) =>
        new(order.TotalAmount, isFirstOrder);
}
