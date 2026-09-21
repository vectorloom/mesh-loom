using Orders.Contracts;
using Orders.Domain;

namespace Orders.Api.Orders;

public static class OrderMapping
{
    public static OrderResponse ToResponse(Order order) => new(
        order.Id,
        order.CustomerId,
        order.Status.ToString(),
        order.TotalAmount,
        order.CreatedAt,
        order.Lines.Select(l => new OrderLineItemResponse(l.ProductId, l.Quantity, l.UnitPrice)).ToList());
}
