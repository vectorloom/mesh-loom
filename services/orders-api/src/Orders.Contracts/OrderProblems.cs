namespace Orders.Contracts;

/// <summary>
/// Milestone 6b: the ProblemDetails "type" of each order-placement problem a caller can act on,
/// so a client can tell them apart without reading the title or detail. Each URI is a short page
/// in docs/problems/.
/// </summary>
public static class OrderProblemTypes
{
    private const string Base = "https://github.com/vectorloom/mesh-loom/blob/main/docs/problems/";

    /// <summary>409: a line's UnitPrice isn't the product's current price. The problem's
    /// <see cref="OrderProblemExtensions.PriceChanges"/> extension lists each such line. Nothing was
    /// written; review the prices and send the order again (the same Idempotency-Key may be
    /// reused).</summary>
    public const string PriceChanged = Base + "price-changed.md";

    /// <summary>422: a line names a product Inventory.Api doesn't know. The problem's
    /// <see cref="OrderProblemExtensions.UnknownLines"/> extension lists each such line.</summary>
    public const string UnknownProduct = Base + "unknown-product.md";

    /// <summary>503: Orders.Api couldn't read current prices from Inventory.Api, so it placed
    /// nothing (it never falls back to the prices it was sent). Safe to retry.</summary>
    public const string PricingUnavailable = Base + "pricing-unavailable.md";

    /// <summary>422: this client already used the Idempotency-Key for a different request body.
    /// Nothing was written; use a new key for a new order.</summary>
    public const string IdempotencyKeyReused = Base + "idempotency-key-reused.md";
}

/// <summary>The extension member names on those problems (camelCase, as serialized).</summary>
public static class OrderProblemExtensions
{
    /// <summary>A list of <see cref="PriceChange"/>.</summary>
    public const string PriceChanges = "priceChanges";

    /// <summary>A list of <see cref="UnknownOrderLine"/>.</summary>
    public const string UnknownLines = "unknownLines";
}

/// <summary>One line of a <see cref="OrderProblemTypes.PriceChanged"/> problem.</summary>
/// <param name="Line">The line's zero-based position in the request's Items.</param>
public record PriceChange(int Line, Guid ProductId, decimal SubmittedPrice, decimal CurrentPrice);

/// <summary>One line of a <see cref="OrderProblemTypes.UnknownProduct"/> problem.</summary>
/// <param name="Line">The line's zero-based position in the request's Items.</param>
public record UnknownOrderLine(int Line, Guid ProductId);
