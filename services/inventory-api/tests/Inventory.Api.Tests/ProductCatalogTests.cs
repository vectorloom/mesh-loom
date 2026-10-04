using System.Net.Http.Json;
using Inventory.Contracts;
using Inventory.Domain;

namespace Inventory.Api.Tests;

/// <summary>
/// GET /v1/products?category= and GET /v1/products/categories (Milestone 5, for the Storefront's
/// category filter). Each test adds products in a category of its own, so the seed data and other
/// tests don't affect the counts.
/// </summary>
[Collection(InventoryApiCollection.Name)]
public class ProductCatalogTests(InventoryApiFixture fixture)
{
    [Fact]
    public async Task CategoryFilter_ReturnsOnlyThatCategory_MatchedExactlyAndCaseInsensitively()
    {
        var category = UniqueCategory();
        await AddProductAsync(category, "Alpha");
        await AddProductAsync(category, "Bravo");
        await AddProductAsync(category + " Extra", "Charlie");

        var page = await fixture.CreateClient().GetFromJsonAsync<PagedResponse<ProductResponse>>(
            $"/v1/products?category={Uri.EscapeDataString(category.ToUpperInvariant())}");

        Assert.Equal(2, page!.TotalCount);
        Assert.Equal(["Alpha", "Bravo"], page.Items.Select(p => p.Name));
        Assert.All(page.Items, p => Assert.Equal(category, p.Category));
    }

    [Fact]
    public async Task CategoryFilter_PagesWithinTheCategory()
    {
        var category = UniqueCategory();
        foreach (var name in new[] { "A", "B", "C" })
        {
            await AddProductAsync(category, name);
        }

        var page = await fixture.CreateClient().GetFromJsonAsync<PagedResponse<ProductResponse>>(
            $"/v1/products?category={Uri.EscapeDataString(category)}&skip=1&take=1");

        Assert.Equal(3, page!.TotalCount);
        Assert.Equal("B", Assert.Single(page.Items).Name);
    }

    [Fact]
    public async Task UnknownCategory_IsAnEmptyPage()
    {
        var page = await fixture.CreateClient().GetFromJsonAsync<PagedResponse<ProductResponse>>(
            $"/v1/products?category={UniqueCategory()}");

        Assert.Equal(0, page!.TotalCount);
        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task WithoutCategory_ListsEveryCategory()
    {
        var category = UniqueCategory();
        await AddProductAsync(category, "Delta");

        var page = await fixture.CreateClient().GetFromJsonAsync<PagedResponse<ProductResponse>>("/v1/products?take=100");
        var total = await fixture.WithDbContextAsync(db => Task.FromResult(db.Products.Count()));

        Assert.Equal(total, page!.TotalCount);
    }

    [Fact]
    public async Task Categories_AreDistinct_AndIncludeEveryCategory()
    {
        var category = UniqueCategory();
        await AddProductAsync(category, "Echo");
        await AddProductAsync(category, "Foxtrot");

        var categories = await fixture.CreateClient().GetFromJsonAsync<List<string>>("/v1/products/categories");

        Assert.Single(categories!, c => c == category);
        Assert.Equal(categories!.Count, categories.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("Hand Tools", categories); // from the seed data
    }

    private static string UniqueCategory() => $"Cat-{Guid.NewGuid():N}"[..20];

    private Task AddProductAsync(string category, string name) =>
        fixture.WithDbContextAsync(db =>
        {
            var id = Guid.NewGuid();
            db.Products.Add(new Product
            {
                Id = id,
                Sku = $"CAT-{id:N}"[..20],
                Name = name,
                Category = category,
                Subcategory = "Test",
                Price = 5m,
                StockLevel = 1,
            });
            return db.SaveChangesAsync();
        });
}
