using System.Security.Claims;
using BuildingBlocks.Observability;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Storefront.Web.Cart;
using Storefront.Web.Checkout;
using Storefront.Web.Downstream;
using Storefront.Web.Errors;
using Storefront.Web.Orders;

namespace Storefront.Web.Api;

// The Storefront's own JSON endpoints for its Vue code. The browser talks only to these; the
// Storefront calls Orders.Api and Inventory.Api server-side. Every state-changing endpoint
// requires an antiforgery token in the X-CSRF-TOKEN header (AutoValidateAntiforgeryToken,
// registered globally in Program.cs). Failures become ProblemDetails (BffExceptionHandler).

/// <summary>Product browsing: anonymous, paged, filterable by category.</summary>
[ApiController]
[Route("api/products")]
public sealed class ProductsApiController(InventoryApiClient inventory) : ControllerBase
{
    public const int PageSize = 12;
    public const int MaxPage = 1000;

    [HttpGet]
    public async Task<ProductPage> List([FromQuery] string? category, [FromQuery] int page = 1, CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, MaxPage);
        category = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        if (category is { Length: > 100 })
        {
            throw BffProblemException.Validation("category", "That category doesn't exist.");
        }

        var result = await inventory.GetProductsAsync(category, (page - 1) * PageSize, PageSize, cancellationToken);
        return new ProductPage(
            result.Items.Select(p => new ProductSummary(p.Id, p.Name, p.Description, p.Category, p.Subcategory, p.Price, p.StockLevel > 0)).ToList(),
            page,
            PageSize,
            result.TotalCount,
            (int)Math.Ceiling(result.TotalCount / (double)PageSize),
            category);
    }

    [HttpGet("categories")]
    public Task<IReadOnlyList<string>> Categories(CancellationToken cancellationToken) => inventory.GetCategoriesAsync(cancellationToken);
}

/// <summary>The session cart: anonymous. Only ProductId and Quantity are stored; every response
/// re-reads names and prices from Inventory.Api.</summary>
[ApiController]
[Route("api/cart")]
public sealed class CartApiController(CartService cart) : ControllerBase
{
    [HttpGet]
    public Task<CartView> Get(CancellationToken cancellationToken) => cart.ViewAsync(cancellationToken);

    [HttpPost("items")]
    public Task<CartView> Add(AddCartItemRequest request, CancellationToken cancellationToken) => cart.AddAsync(request, cancellationToken);

    [HttpPut("items/{productId:guid}")]
    public Task<CartView> Update(Guid productId, UpdateCartItemRequest request, CancellationToken cancellationToken) =>
        cart.UpdateAsync(productId, request, cancellationToken);

    [HttpDelete("items/{productId:guid}")]
    public Task<CartView> Remove(Guid productId, CancellationToken cancellationToken) => cart.RemoveAsync(productId, cancellationToken);
}

/// <summary>Checkout: signed-in customers only.</summary>
[ApiController]
[Authorize]
[Route("api/checkout")]
public sealed class CheckoutApiController(CheckoutService checkout) : ControllerBase
{
    [HttpGet("payment-methods")]
    public IReadOnlyList<PaymentOption> PaymentMethods() => TestPaymentTokens.Options;

    /// <summary>Milestone 6b part 5: the order summary the checkout page shows, which is also the
    /// attempt's snapshot: placing the order charges exactly these prices.</summary>
    [HttpGet("summary")]
    public Task<CartView> Summary(CancellationToken cancellationToken) => checkout.OpenAsync(cancellationToken);

    [HttpPost]
    public async Task<ActionResult<CheckoutResult>> PlaceOrder(CheckoutRequest request, CancellationToken cancellationToken)
    {
        var result = await checkout.PlaceOrderAsync(User.CustomerId(), request, cancellationToken);
        return Created($"/orders/{result.OrderId}", result);
    }
}

/// <summary>The signed-in customer's orders. Ownership is checked here: someone else's order is a
/// 404, exactly like one that doesn't exist (no IDOR through the BFF). This check is per
/// customer and stays after Milestone 6b: Orders.Api now scopes its partner reads per client (the
/// Storefront's token sees only orders the Storefront placed), but every Storefront customer's
/// orders are placed by that one client, so only this check keeps one customer out of another's.</summary>
[ApiController]
[Authorize]
[Route("api/orders")]
public sealed class OrdersApiController(OrdersApiClient orders) : ControllerBase
{
    public const int PageSize = 10;

    [HttpGet("{orderId:guid}")]
    public async Task<OrderView> Get(Guid orderId, CancellationToken cancellationToken)
    {
        MeshLoomTelemetry.TagOrder(orderId);
        var order = await orders.GetOrderAsync(orderId, cancellationToken);
        if (order is null || order.CustomerId != User.CustomerId())
        {
            throw BffProblemException.NotFound("We couldn't find that order.");
        }

        return OrderStatusText.ToView(order);
    }

    [HttpGet]
    public async Task<OrderListView> List([FromQuery] int page = 1, CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, ProductsApiController.MaxPage);
        var result = await orders.ListOrdersAsync(User.CustomerId(), (page - 1) * PageSize, PageSize, cancellationToken);
        return new OrderListView(
            result.Items.Where(o => o.CustomerId == User.CustomerId()).Select(OrderStatusText.ToSummary).ToList(),
            page,
            PageSize,
            result.TotalCount,
            (int)Math.Ceiling(result.TotalCount / (double)PageSize));
    }
}

public static class CustomerClaims
{
    /// <summary>The CustomerId on the customer's orders: their Identity user id.</summary>
    public static string CustomerId(this ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("The user has no id.");
}
