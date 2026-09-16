using System.ComponentModel.DataAnnotations;

namespace Inventory.Domain;

/// <summary>
/// A sellable item tracked by Inventory.Api. Seeded from the Zava DIY sample dataset
/// (see /seed-data/NOTICE-ZAVA.md) on Development startup.
/// </summary>
public class Product
{
    public Guid Id { get; set; }

    public required string Sku { get; set; }

    public required string Name { get; set; }

    public string Description { get; set; } = string.Empty;

    public required string Category { get; set; }

    public required string Subcategory { get; set; }

    public decimal Price { get; set; }

    public int StockLevel { get; set; }

    /// <summary>
    /// EF Core concurrency token (SQL Server ROWVERSION). Protects against lost updates
    /// when two reservations race for the same product's remaining stock.
    /// </summary>
    [Timestamp]
    public byte[] RowVersion { get; set; } = [];
}
