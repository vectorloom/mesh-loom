using System.Net;
using System.Net.Http.Json;
using Inventory.Contracts;
using Inventory.Domain;

namespace Inventory.Api.Tests;

/// <summary>
/// GET /v1/products/batch?ids=a,b,c (Milestone 6b, for Orders.Api's re-pricing): several products
/// in one read, open like the other product reads, unknown ids left out, at most
/// <see cref="ProductBatch.MaxIds"/> distinct ids.
/// </summary>
[Collection(InventoryApiCollection.Name)]
public class ProductBatchTests(InventoryApiFixture fixture)
{
    [Fact]
    public async Task ReturnsTheKnownProducts_AndLeavesOutUnknownIds()
    {
        var first = await AddProductAsync(12.50m);
        var second = await AddProductAsync(99.99m);
        var unknown = Guid.NewGuid();

        var response = await fixture.CreateClient().GetAsync("/" + ProductBatch.For([first, unknown, second]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var products = await response.Content.ReadFromJsonAsync<List<ProductResponse>>();
        Assert.NotNull(products);
        Assert.Equal(new[] { first, second }.Order(), products.Select(p => p.Id).Order());
        Assert.Equal(12.50m, products.Single(p => p.Id == first).Price);
        Assert.Equal(99.99m, products.Single(p => p.Id == second).Price);
    }

    [Fact]
    public async Task OnlyUnknownIds_IsAnEmptyList_NotAnError()
    {
        var products = await fixture.CreateClient().GetFromJsonAsync<List<ProductResponse>>("/" + ProductBatch.For([Guid.NewGuid()]));

        Assert.Empty(products!);
    }

    [Fact]
    public async Task ADuplicateId_CountsOnce()
    {
        var id = await AddProductAsync(3m);
        var ids = Enumerable.Repeat(id, ProductBatch.MaxIds + 5).ToList(); // over the cap, but one distinct id

        var products = await fixture.CreateClient().GetFromJsonAsync<List<ProductResponse>>("/" + ProductBatch.For(ids));

        Assert.Equal(id, Assert.Single(products!).Id);
    }

    [Fact]
    public async Task UpToTheCap_IsAccepted_AndOneMore_Is400()
    {
        var atCap = Enumerable.Range(0, ProductBatch.MaxIds).Select(_ => Guid.NewGuid()).ToList();
        var client = fixture.CreateClient();

        var accepted = await client.GetAsync("/" + ProductBatch.For(atCap));
        var refused = await client.GetAsync("/" + ProductBatch.For([.. atCap, Guid.NewGuid()]));

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("ids", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/v1/products/batch")]
    [InlineData("/v1/products/batch?ids=")]
    [InlineData("/v1/products/batch?ids=,,")]
    [InlineData("/v1/products/batch?ids=not-a-guid")]
    public async Task NoIds_OrOneThatIsNotAGuid_Is400(string url)
    {
        var response = await fixture.CreateClient().GetAsync(url);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task IdsWithSpaces_AreTrimmed()
    {
        var id = await AddProductAsync(7m);

        var products = await fixture.CreateClient().GetFromJsonAsync<List<ProductResponse>>($"/v1/products/batch?ids=%20{id}%20,{Guid.NewGuid()}");

        Assert.Equal(id, Assert.Single(products!).Id);
    }

    private async Task<Guid> AddProductAsync(decimal price)
    {
        var id = Guid.NewGuid();
        await fixture.WithDbContextAsync(db =>
        {
            db.Products.Add(new Product
            {
                Id = id,
                Sku = $"BAT-{id:N}"[..20],
                Name = $"Batch {id:N}"[..20],
                Category = "Batch Test",
                Subcategory = "Test",
                Price = price,
                StockLevel = 1,
            });
            return db.SaveChangesAsync();
        });
        return id;
    }
}
