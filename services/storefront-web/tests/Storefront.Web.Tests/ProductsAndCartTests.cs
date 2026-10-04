using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Storefront.Web.Api;
using Storefront.Web.Tests.Support;

namespace Storefront.Web.Tests;

/// <summary>GET /api/products (paging and the category filter passed through to Inventory.Api)
/// and the session cart (add, update, remove, and their limits).</summary>
public sealed class ProductsAndCartTests(StorefrontFactory factory) : IClassFixture<StorefrontFactory>
{
    [Fact]
    public async Task Products_PassPagingAndCategoryThrough_AndHideStockCounts()
    {
        var category = $"Cat-{Guid.NewGuid():N}";
        for (var i = 0; i < 14; i++)
        {
            factory.Inventory.Add($"{category}-item-{i:D2}", 5m + i, stock: i == 13 ? 0 : 5, category: category);
        }

        using var browser = factory.Browser();
        var page = await browser.Http.GetFromJsonAsync<ProductPage>($"/api/products?category={category}&page=2");

        Assert.Contains(factory.Inventory.Requests, r => r.PathAndQuery == $"/v1/products?skip=12&take=12&category={category}");
        Assert.Equal(2, page!.Page);
        Assert.Equal(14, page.TotalCount);
        Assert.Equal(2, page.TotalPages);
        Assert.Equal(category, page.Category);
        Assert.Equal(2, page.Items.Count);
        Assert.False(page.Items.Single(p => p.Name.EndsWith("13", StringComparison.Ordinal)).InStock);

        var json = await browser.Http.GetStringAsync($"/api/products?category={category}");
        Assert.DoesNotContain("stockLevel", json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("0", "/v1/products?skip=0&take=12")]
    [InlineData("-5", "/v1/products?skip=0&take=12")]
    [InlineData("99999", "/v1/products?skip=11988&take=12")]
    public async Task Products_ClampThePage(string page, string expectedDownstream)
    {
        using var browser = factory.Browser();

        var response = await browser.Http.GetAsync($"/api/products?page={page}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(factory.Inventory.Requests, r => r.PathAndQuery == expectedDownstream);
    }

    [Fact]
    public async Task Categories_ComeFromInventory()
    {
        factory.Inventory.Add("Plunger", 9m, category: "Plumbing");
        using var browser = factory.Browser();

        var categories = await browser.Http.GetFromJsonAsync<List<string>>("/api/products/categories");

        Assert.Contains("Plumbing", categories!);
    }

    [Fact]
    public async Task Cart_AddUpdateRemove_UsingInventorysCurrentNamesAndPrices()
    {
        var hammer = factory.Inventory.Add("Hammer", 20m);
        var saw = factory.Inventory.Add("Saw", 30m);
        using var browser = factory.Browser();

        var added = await Read<CartView>(await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(hammer.Id, 2)));
        Assert.Equal(40m, added.Total);
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(saw.Id, 1));
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(hammer.Id, 1)); // merges

        var updated = await Read<CartView>(await browser.SendAsync(HttpMethod.Put, $"/api/cart/items/{saw.Id}", new UpdateCartItemRequest(4)));
        Assert.Equal(3, updated.Lines.Single(l => l.ProductId == hammer.Id).Quantity);
        Assert.Equal(4, updated.Lines.Single(l => l.ProductId == saw.Id).Quantity);

        // The cart stores no price: a price change at Inventory shows up at once.
        factory.Inventory.SetPrice(hammer.Id, 25m);
        var view = await browser.Http.GetFromJsonAsync<CartView>("/api/cart");
        Assert.Equal((3 * 25m) + (4 * 30m), view!.Total);
        Assert.Equal("Hammer", view.Lines.Single(l => l.ProductId == hammer.Id).Name);

        var removed = await Read<CartView>(await browser.SendAsync(HttpMethod.Delete, $"/api/cart/items/{hammer.Id}"));
        Assert.Equal(saw.Id, Assert.Single(removed.Lines).ProductId);

        // Removing again is not an error.
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Delete, $"/api/cart/items/{hammer.Id}")).StatusCode);
    }

    [Fact]
    public async Task Cart_IsPerSession()
    {
        var item = factory.Inventory.Add("Level", 15m);
        using var first = factory.Browser();
        using var second = factory.Browser();

        await first.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));

        Assert.Empty((await second.Http.GetFromJsonAsync<CartView>("/api/cart"))!.Lines);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(11)]
    [InlineData(int.MaxValue)]
    public async Task Cart_RejectsAQuantityOutsideOneToTen(int quantity)
    {
        var item = factory.Inventory.Add("Chisel", 12m);
        using var browser = factory.Browser();

        var response = await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, quantity));

        await AssertFieldErrorAsync(response, "quantity");
        Assert.Empty((await browser.Http.GetFromJsonAsync<CartView>("/api/cart"))!.Lines);
    }

    [Fact]
    public async Task Cart_RejectsGoingOverTheMaximumByAddingAgain_AndUpdatesOutOfRange()
    {
        var item = factory.Inventory.Add("Clamp", 8m);
        using var browser = factory.Browser();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 8));

        await AssertFieldErrorAsync(await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 3)), "quantity");
        await AssertFieldErrorAsync(await browser.SendAsync(HttpMethod.Put, $"/api/cart/items/{item.Id}", new UpdateCartItemRequest(11)), "quantity");

        Assert.Equal(8, Assert.Single((await browser.Http.GetFromJsonAsync<CartView>("/api/cart"))!.Lines).Quantity);
    }

    [Fact]
    public async Task Cart_RejectsAnUnknownProduct()
    {
        using var browser = factory.Browser();

        var response = await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(Guid.NewGuid(), 1));

        await AssertFieldErrorAsync(response, "productId");
        Assert.Empty((await browser.Http.GetFromJsonAsync<CartView>("/api/cart"))!.Lines);
    }

    [Fact]
    public async Task Cart_HoldsAtMostTwentyDifferentItems()
    {
        using var browser = factory.Browser();
        for (var i = 0; i < 20; i++)
        {
            var added = await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(factory.Inventory.Add($"Bulk {i}", 1m).Id, 1));
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        }

        var response = await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(factory.Inventory.Add("One too many", 1m).Id, 1));

        await AssertFieldErrorAsync(response, "productId");
    }

    [Fact]
    public async Task Cart_UpdatingAnItemNotInTheCart_Is404()
    {
        using var browser = factory.Browser();

        var response = await browser.SendAsync(HttpMethod.Put, $"/api/cart/items/{Guid.NewGuid()}", new UpdateCartItemRequest(1));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Cart_ShowsAProductInventoryNoLongerKnows_AsUnavailable()
    {
        var item = factory.Inventory.Add("Discontinued", 3m);
        using var browser = factory.Browser();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));

        factory.Inventory.Products.TryRemove(item.Id, out _);
        var view = await browser.Http.GetFromJsonAsync<CartView>("/api/cart");

        Assert.Empty(view!.Lines);
        Assert.Equal(item.Id, Assert.Single(view.Unavailable));
    }

    internal static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    internal static async Task AssertFieldErrorAsync(HttpResponseMessage response, string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty(field, out var messages), $"No error for {field}: {problem.RootElement}");
        Assert.False(string.IsNullOrWhiteSpace(messages[0].GetString()));
    }
}
