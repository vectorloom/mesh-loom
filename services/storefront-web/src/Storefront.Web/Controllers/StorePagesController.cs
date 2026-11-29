using BuildingBlocks.Observability;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Storefront.Web.Api;
using Storefront.Web.Downstream;

namespace Storefront.Web.Controllers;

public sealed record OrderPageModel(Guid OrderId, IReadOnlyDictionary<Guid, string> ProductNames);

/// <summary>
/// The server-rendered pages that host the Vue apps (navigation between them is ordinary page
/// loads, not a SPA). Browsing and the cart are anonymous; checkout and the order pages need a
/// signed-in customer.
/// </summary>
public sealed class StorePagesController(OrdersApiClient orders, InventoryApiClient inventory) : Controller
{
    [HttpGet("/cart")]
    public IActionResult Cart() => View();

    /// <summary>The page's Vue code loads GET /api/checkout/summary before it shows the form,
    /// which takes the attempt's snapshot and Idempotency-Key (CheckoutService.OpenAsync), so the
    /// POSTs of a double click find the same ones in the session.</summary>
    [Authorize]
    [HttpGet("/checkout")]
    public IActionResult Checkout() => View();

    [Authorize]
    [HttpGet("/orders")]
    public IActionResult Orders() => View();

    /// <summary>
    /// The order status page. Ownership is checked here as well as in the API: another customer's
    /// order is the same "not found" page as one that doesn't exist. Per customer, so it stays
    /// after Milestone 6b: Orders.Api's own check is per client, and every Storefront customer's
    /// order belongs to the Storefront's one client (see OrdersApiController). Product names are looked up
    /// once, server-side, so the page's polling only needs the status.
    /// </summary>
    [Authorize]
    [HttpGet("/orders/{orderId:guid}")]
    public async Task<IActionResult> Order(Guid orderId, CancellationToken cancellationToken)
    {
        MeshLoomTelemetry.TagOrder(orderId);
        var order = await orders.GetOrderAsync(orderId, cancellationToken);
        if (order is null || order.CustomerId != User.CustomerId())
        {
            return NotFound();
        }

        var names = new Dictionary<Guid, string>();
        foreach (var productId in order.Items.Select(i => i.ProductId).Distinct())
        {
            names[productId] = (await inventory.GetProductAsync(productId, cancellationToken))?.Name ?? "Unavailable product";
        }

        return View(new OrderPageModel(orderId, names));
    }
}
