using Orders.Contracts;
using Storefront.Web.Api;

namespace Storefront.Web.Orders;

/// <summary>
/// Human-readable text and progress for every order status (Orders.Domain's OrderStatus names,
/// as OrderResponse carries them). Unknown statuses (a newer Orders.Api) still render.
/// </summary>
public static class OrderStatusText
{
    /// <summary>Placed, stock reserved, paid, shipped, completed.</summary>
    public const int Steps = 4;

    private static readonly Dictionary<string, (string Text, int Step, bool Terminal, bool Problem)> Statuses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Pending"] = ("We've received your order and are getting started.", 0, false, false),
        ["PendingReview"] = ("Your order is held for a quick manual review.", 0, false, false),
        ["InventoryReserved"] = ("Your items are reserved.", 1, false, false),
        ["PaymentCharged"] = ("Your payment went through.", 2, false, false),
        ["Shipped"] = ("Your order has shipped.", 3, false, false),
        ["Completed"] = ("Your order is complete.", 4, true, false),
        ["Failed"] = ("We couldn't complete your order.", 0, true, true),
        ["Compensated"] = ("We couldn't complete your order, so we reversed any charge and released the stock we were holding.", 0, true, true),
    };

    public static string Text(string status) =>
        Statuses.TryGetValue(status, out var s) ? s.Text : $"Status: {status}";

    public static bool IsTerminal(string status) => Statuses.TryGetValue(status, out var s) && s.Terminal;

    public static OrderView ToView(OrderResponse order)
    {
        var known = Statuses.TryGetValue(order.Status, out var s);
        return new OrderView(
            order.OrderId,
            order.Status,
            Text(order.Status),
            order.StatusReason,
            order.TrackingNumber,
            known ? s.Step : 0,
            known && s.Terminal,
            known && s.Problem,
            order.TotalAmount,
            order.CreatedAt,
            order.Items.Select(i => new OrderLineView(i.ProductId, i.Quantity, i.UnitPrice, i.UnitPrice * i.Quantity)).ToList());
    }

    public static OrderSummaryView ToSummary(OrderResponse order)
    {
        var known = Statuses.TryGetValue(order.Status, out var s);
        return new OrderSummaryView(
            order.OrderId,
            order.Status,
            Text(order.Status),
            known && s.Terminal,
            known && s.Problem,
            order.TotalAmount,
            order.CreatedAt,
            order.Items.Sum(i => i.Quantity));
    }
}
