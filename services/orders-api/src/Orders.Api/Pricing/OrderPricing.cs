using Inventory.Contracts;
using Orders.Contracts;

namespace Orders.Api.Pricing;

/// <summary>
/// Milestone 6b: checks an order's lines against Inventory.Api's current products. Orders.Api
/// doesn't take a price on trust: every line must name a product Inventory.Api knows, and its
/// UnitPrice must be that product's current price, or the order is refused before anything is
/// written.
/// <para>
/// <b>The comparison is exact decimal equality</b> (<c>==</c> on <see cref="decimal"/>, which compares
/// values, not scale: 10, 10.0 and 10.00 are equal; 9.999 and 10.00 are not). Both sides are
/// decimal end to end (JSON number to <see cref="decimal"/>, SQL decimal(18,2) in both databases), so
/// there is no binary floating-point error to allow for, and any tolerance would let a caller
/// shave every line by that much.
/// </para>
/// <para>
/// Inventory.Api has no active/inactive flag on a product, so "unknown" (absent from the batch
/// read) is the only availability rule. Stock is not checked here: the saga reserves it.
/// </para>
/// </summary>
public static class OrderPricing
{
    /// <summary>
    /// The current unit price of each line, in line order. Throws
    /// <see cref="UnknownProductsException"/> (422) if any line's product is unknown, which takes
    /// precedence because such a line can't be priced at all; otherwise
    /// <see cref="PriceChangedException"/> (409) listing every line whose price differs.
    /// </summary>
    public static IReadOnlyList<decimal> CurrentPrices(
        IReadOnlyList<CreateOrderLineItemRequest> lines,
        IReadOnlyDictionary<Guid, ProductResponse> products)
    {
        var unknown = lines
            .Select((line, index) => (line, index))
            .Where(x => !products.ContainsKey(x.line.ProductId))
            .Select(x => new UnknownOrderLine(x.index, x.line.ProductId))
            .ToList();
        if (unknown.Count > 0)
        {
            throw new UnknownProductsException(unknown);
        }

        var changed = lines
            .Select((line, index) => (line, index, current: products[line.ProductId].Price))
            .Where(x => x.line.UnitPrice != x.current)
            .Select(x => new PriceChange(x.index, x.line.ProductId, x.line.UnitPrice, x.current))
            .ToList();
        if (changed.Count > 0)
        {
            throw new PriceChangedException(changed);
        }

        return lines.Select(line => products[line.ProductId].Price).ToList();
    }
}

/// <summary>Lines naming products Inventory.Api doesn't know: a 422 naming each line.</summary>
public sealed class UnknownProductsException(IReadOnlyList<UnknownOrderLine> lines)
    : Exception($"{lines.Count} line(s) name a product Inventory.Api doesn't know.")
{
    public IReadOnlyList<UnknownOrderLine> Lines { get; } = lines;
}

/// <summary>Lines whose UnitPrice isn't the current price: a 409 (type
/// <see cref="OrderProblemTypes.PriceChanged"/>) listing each one.</summary>
public sealed class PriceChangedException(IReadOnlyList<PriceChange> changes)
    : Exception($"{changes.Count} line(s) have a price that isn't the current one.")
{
    public IReadOnlyList<PriceChange> Changes { get; } = changes;
}
