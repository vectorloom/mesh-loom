namespace Storefront.Web.Api;

// The Storefront's own JSON shapes for its Vue code (/api/...). They expose only what the pages
// show: no stock counts, no downstream URLs, ids of other systems only where the page links them.

public sealed record ProductSummary(Guid Id, string Name, string Description, string Category, string Subcategory, decimal Price, bool InStock);

public sealed record ProductPage(IReadOnlyList<ProductSummary> Items, int Page, int PageSize, int TotalCount, int TotalPages, string? Category);

public sealed record CartLineView(Guid ProductId, string Name, decimal UnitPrice, int Quantity, decimal LineTotal);

/// <param name="Unavailable">Lines whose product Inventory.Api no longer knows; checkout refuses
/// them until they are removed.</param>
public sealed record CartView(IReadOnlyList<CartLineView> Lines, IReadOnlyList<Guid> Unavailable, int ItemCount, decimal Total, int MaxQuantityPerLine);

public sealed record AddCartItemRequest(Guid ProductId, int Quantity);

public sealed record UpdateCartItemRequest(int Quantity);

public sealed record ShippingForm(string? RecipientName, string? Address);

/// <param name="PaymentMethodToken">One of the fake test tokens offered by the checkout page
/// (<see cref="Checkout.TestPaymentTokens"/>), never card data.</param>
public sealed record CheckoutRequest(string? PaymentMethodToken, ShippingForm? Shipping);

public sealed record CheckoutResult(Guid OrderId, string Status);

/// <summary>Milestone 6b: one line whose price changed under a checkout (the 409 banner).</summary>
public sealed record PriceChangeView(Guid ProductId, string Name, decimal OldPrice, decimal NewPrice);

public sealed record OrderLineView(Guid ProductId, int Quantity, decimal UnitPrice, decimal LineTotal);

/// <param name="Step">Position on the progress bar (0 to <see cref="Orders.OrderStatusText.Steps"/>).</param>
/// <param name="IsTerminal">Completed, Failed or Compensated: the page stops polling.</param>
public sealed record OrderView(
    Guid OrderId,
    string Status,
    string StatusText,
    string? StatusReason,
    string? TrackingNumber,
    int Step,
    bool IsTerminal,
    bool IsProblem,
    decimal Total,
    DateTimeOffset CreatedAt,
    IReadOnlyList<OrderLineView> Lines);

public sealed record OrderSummaryView(Guid OrderId, string Status, string StatusText, bool IsTerminal, bool IsProblem, decimal Total, DateTimeOffset CreatedAt, int ItemCount);

public sealed record OrderListView(IReadOnlyList<OrderSummaryView> Items, int Page, int PageSize, int TotalCount, int TotalPages);

public sealed record PaymentOption(string Token, string Label);
