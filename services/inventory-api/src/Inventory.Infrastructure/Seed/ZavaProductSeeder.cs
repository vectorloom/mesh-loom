using System.Text.Json;
using System.Text.Json.Serialization;
using Inventory.Domain;
using Microsoft.Extensions.Logging;

namespace Inventory.Infrastructure.Seed;

/// <summary>
/// Loads the Zava DIY sample dataset (see /seed-data/NOTICE-ZAVA.md) into InventoryDb on
/// Development startup. Safe to run on every startup: products already present (matched by
/// Sku) are left untouched.
/// </summary>
public static class ZavaProductSeeder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static async Task SeedAsync(InventoryDbContext db, string seedFilePath, ILogger logger, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(seedFilePath))
        {
            logger.LogWarning("Zava seed file not found at {SeedFilePath}; skipping product seeding.", seedFilePath);
            return;
        }

        var existingSkus = await Task.Run(() => db.Products.Select(p => p.Sku).ToHashSet(), cancellationToken);

        await using var stream = File.OpenRead(seedFilePath);
        var records = await JsonSerializer.DeserializeAsync<List<ZavaProductRecord>>(stream, JsonOptions, cancellationToken)
            ?? [];

        var added = 0;
        foreach (var record in records)
        {
            if (existingSkus.Contains(record.Sku))
            {
                continue;
            }

            db.Products.Add(new Product
            {
                Id = Guid.NewGuid(),
                Sku = record.Sku,
                Name = record.Name,
                Description = record.Description,
                Category = record.Category,
                Subcategory = record.Subcategory,
                Price = record.Price,
                StockLevel = record.StockLevel,
            });
            added++;
        }

        if (added > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Seeded {Count} products from the Zava DIY sample dataset.", added);
        }
    }

    private sealed class ZavaProductRecord
    {
        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("sku")]
        public required string Sku { get; init; }

        [JsonPropertyName("category")]
        public required string Category { get; init; }

        [JsonPropertyName("subcategory")]
        public required string Subcategory { get; init; }

        [JsonPropertyName("price")]
        public decimal Price { get; init; }

        [JsonPropertyName("description")]
        public string Description { get; init; } = string.Empty;

        [JsonPropertyName("stockLevel")]
        public int StockLevel { get; init; }
    }
}
