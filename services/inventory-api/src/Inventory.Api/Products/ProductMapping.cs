using Inventory.Contracts;
using Inventory.Domain;

namespace Inventory.Api.Products;

public static class ProductMapping
{
    public static ProductResponse ToResponse(this Product product) => new(
        product.Id,
        product.Sku,
        product.Name,
        product.Description,
        product.Category,
        product.Subcategory,
        product.Price,
        product.StockLevel);
}
