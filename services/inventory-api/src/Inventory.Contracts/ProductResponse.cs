namespace Inventory.Contracts;

public record ProductResponse(
    Guid Id,
    string Sku,
    string Name,
    string Description,
    string Category,
    string Subcategory,
    decimal Price,
    int StockLevel);
