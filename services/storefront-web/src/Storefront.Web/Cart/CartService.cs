using Inventory.Contracts;
using Microsoft.Extensions.Options;
using Storefront.Web.Api;
using Storefront.Web.Downstream;
using Storefront.Web.Errors;

namespace Storefront.Web.Cart;

/// <summary>
/// Cart operations on the <see cref="SessionCart"/>. Quantities stay within
/// <see cref="CartOptions"/>; a product Inventory.Api doesn't know can't be added. Every view
/// re-reads names and prices from Inventory.Api, so the browser never supplies either.
/// </summary>
public sealed class CartService(SessionCart cart, InventoryApiClient inventory, IOptions<CartOptions> options)
{
    private CartOptions Limits => options.Value;

    public async Task<CartView> ViewAsync(CancellationToken cancellationToken)
    {
        var lines = await cart.GetAsync(cancellationToken);
        var products = await LookUpAsync(lines, cancellationToken);
        var views = new List<CartLineView>();
        var unavailable = new List<Guid>();
        foreach (var line in lines)
        {
            if (products[line.ProductId] is { } product)
            {
                views.Add(new CartLineView(product.Id, product.Name, product.Price, line.Quantity, product.Price * line.Quantity));
            }
            else
            {
                unavailable.Add(line.ProductId);
            }
        }

        return new CartView(views, unavailable, views.Sum(v => v.Quantity), views.Sum(v => v.LineTotal), Limits.MaxQuantityPerLine);
    }

    public async Task<CartView> AddAsync(AddCartItemRequest request, CancellationToken cancellationToken)
    {
        ValidateQuantity(request.Quantity);
        var lines = (await cart.GetAsync(cancellationToken)).ToList();
        var existing = lines.FindIndex(l => l.ProductId == request.ProductId);
        var quantity = request.Quantity + (existing >= 0 ? lines[existing].Quantity : 0);
        if (quantity > Limits.MaxQuantityPerLine)
        {
            throw BffProblemException.Validation("quantity", $"You can have at most {Limits.MaxQuantityPerLine} of one item in your cart.");
        }

        if (existing < 0 && lines.Count >= Limits.MaxLines)
        {
            throw BffProblemException.Validation("productId", $"Your cart can hold at most {Limits.MaxLines} different items.");
        }

        if (request.ProductId == Guid.Empty || await inventory.GetProductAsync(request.ProductId, cancellationToken) is null)
        {
            throw BffProblemException.Validation("productId", "That product isn't available.");
        }

        if (existing >= 0)
        {
            lines[existing] = lines[existing] with { Quantity = quantity };
        }
        else
        {
            lines.Add(new CartLine(request.ProductId, quantity));
        }

        await cart.SaveAsync(lines, cancellationToken);
        return await ViewAsync(cancellationToken);
    }

    public async Task<CartView> UpdateAsync(Guid productId, UpdateCartItemRequest request, CancellationToken cancellationToken)
    {
        ValidateQuantity(request.Quantity);
        var lines = (await cart.GetAsync(cancellationToken)).ToList();
        var index = lines.FindIndex(l => l.ProductId == productId);
        if (index < 0)
        {
            throw BffProblemException.NotFound("That item isn't in your cart.");
        }

        lines[index] = lines[index] with { Quantity = request.Quantity };
        await cart.SaveAsync(lines, cancellationToken);
        return await ViewAsync(cancellationToken);
    }

    /// <summary>Removing an item that isn't there is not an error.</summary>
    public async Task<CartView> RemoveAsync(Guid productId, CancellationToken cancellationToken)
    {
        var lines = (await cart.GetAsync(cancellationToken)).Where(l => l.ProductId != productId).ToList();
        await cart.SaveAsync(lines, cancellationToken);
        return await ViewAsync(cancellationToken);
    }

    /// <summary>Each line's product as Inventory.Api has it now (null if unknown).</summary>
    public async Task<IReadOnlyDictionary<Guid, ProductResponse?>> LookUpAsync(IReadOnlyList<CartLine> lines, CancellationToken cancellationToken)
    {
        var products = new Dictionary<Guid, ProductResponse?>();
        foreach (var line in lines)
        {
            products[line.ProductId] = await inventory.GetProductAsync(line.ProductId, cancellationToken);
        }

        return products;
    }

    private void ValidateQuantity(int quantity)
    {
        if (quantity < 1 || quantity > Limits.MaxQuantityPerLine)
        {
            throw BffProblemException.Validation("quantity", $"Choose a quantity from 1 to {Limits.MaxQuantityPerLine}.");
        }
    }
}
