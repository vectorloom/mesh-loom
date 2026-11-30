using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Orders.Contracts;
using Storefront.Web.Api;
using Storefront.Web.Errors;
using Storefront.Web.Tests.Support;

namespace Storefront.Web.Tests;

/// <summary>
/// Milestone 6b part 5: the customer pays exactly the prices the checkout page showed. Loading the
/// page (GET /api/checkout/summary) snapshots the cart's lines and prices with the attempt's key;
/// placing the order sends the snapshot, without reading Inventory.Api again. A price that changes
/// in between is Orders.Api's 409 (the fake checks prices against the fake Inventory.Api, as
/// Orders.Api does); a cart that changes in between never reaches Orders.Api. Either way the next
/// page load has a new snapshot and a new key.
/// </summary>
public sealed class CheckoutSnapshotTests(StorefrontFactory factory) : IClassFixture<StorefrontFactory>
{
    private static readonly ShippingForm Shipping = new("Ada Lovelace", "1 Analytical Engine Way, London");

    [Fact]
    public async Task TheHappyPath_SendsTheSnapshotsPrices_AndItsKey_WithoutReadingInventoryAgain()
    {
        var saw = factory.Inventory.Add("Bow Saw", 31.50m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(saw.Id, 2));

        var page = await browser.OpenCheckoutAsync();
        // A reload with the cart unchanged shows the same snapshot, without pricing it again.
        var readsAfterFirstLoad = InventoryProductReads();
        var reloaded = await browser.OpenCheckoutAsync();
        var response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(new CartLineView(saw.Id, "Bow Saw", 31.50m, 2, 63.00m), Assert.Single(page.Lines));
        Assert.Equal(page.Lines, reloaded.Lines);
        Assert.Equal(readsAfterFirstLoad, InventoryProductReads());
        var post = Assert.Single(PostsFor(saw.Id));
        var sent = JsonSerializer.Deserialize<CreateOrderRequest>(post.Body, JsonSerializerOptions.Web)!;
        Assert.Equal(31.50m, Assert.Single(sent.Items).UnitPrice);
        Assert.False(string.IsNullOrEmpty(post.IdempotencyKey));
    }

    /// <summary>The key sent is the one stored with the snapshot: a second click after a failure
    /// sends the same key and the same body.</summary>
    [Fact]
    public async Task ARetryByTheCustomer_SendsTheStoredKey_AndTheSameBody()
    {
        var item = factory.Inventory.Add("Try Square", 12m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        await browser.OpenCheckoutAsync();
        factory.Orders.Override = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        try
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping))).StatusCode);
        }
        finally
        {
            factory.Orders.Override = null;
        }

        Assert.Equal(HttpStatusCode.Created, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping))).StatusCode);

        var posts = PostsFor(item.Id);
        Assert.True(posts.Count >= 2);
        Assert.Single(posts.Select(p => p.IdempotencyKey).Distinct());
        Assert.Single(posts.Select(p => p.Body).Distinct());
    }

    [Fact]
    public async Task APriceChangeBetweenPageLoadAndSubmit_Is409_WithTheBanner_AndNoOrder_ThenTheNextLoadHasTheNewPriceAndANewKey()
    {
        var plane = factory.Inventory.Add("Block Plane", 50m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(plane.Id, 1));
        Assert.Equal(50m, Assert.Single((await browser.OpenCheckoutAsync()).Lines).UnitPrice);
        var placedBefore = factory.Orders.Placed.Count;

        factory.Inventory.SetPrice(plane.Id, 60m);
        var refused = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(BffProblemException.PriceChangedType, problem.GetProperty("type").GetString());
        Assert.Equal(
            new PriceChangeView(plane.Id, "Block Plane", 50m, 60m),
            Assert.Single(problem.GetProperty("priceChanges").Deserialize<List<PriceChangeView>>(JsonSerializerOptions.Web)!));
        Assert.Equal(placedBefore, factory.Orders.Placed.Count);
        Assert.Single((await browser.Http.GetFromJsonAsync<CartView>("/api/cart"))!.Lines);

        // The next load: the new price, a new snapshot and key; placing it charges 60.
        Assert.Equal(60m, Assert.Single((await browser.OpenCheckoutAsync()).Lines).UnitPrice);
        Assert.Equal(HttpStatusCode.Created, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping))).StatusCode);
        var posts = PostsFor(plane.Id);
        Assert.Equal(2, posts.Count);
        Assert.NotEqual(posts[0].IdempotencyKey, posts[1].IdempotencyKey);
        Assert.Equal(60m, Assert.Single(JsonSerializer.Deserialize<CreateOrderRequest>(posts[1].Body, JsonSerializerOptions.Web)!.Items).UnitPrice);
    }

    /// <summary>Changed in another tab: the cart holds something the submitted page never showed.
    /// Orders.Api isn't called; the next load prices the new cart under a new key.</summary>
    [Fact]
    public async Task ACartChangedAfterPageLoad_NeverReachesOrdersApi_AndTheNextLoadHasANewSnapshotAndKey()
    {
        var first = factory.Inventory.Add("Marking Gauge", 15m);
        var second = factory.Inventory.Add("Bevel", 9m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(first.Id, 1));
        await browser.OpenCheckoutAsync();
        // One failed submit, so the first attempt's key is known.
        factory.Orders.Override = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        try
        {
            await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));
        }
        finally
        {
            factory.Orders.Override = null;
        }

        var firstKey = PostsFor(first.Id).Select(p => p.IdempotencyKey).Distinct().Single();

        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(second.Id, 2));
        var postsBefore = factory.Orders.OrderCalls.Count(r => r.Method == HttpMethod.Post);
        var changed = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));

        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        var problem = await changed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(BffProblemException.CartChangedType, problem.GetProperty("type").GetString());
        Assert.StartsWith("Your cart changed", problem.GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Equal(postsBefore, factory.Orders.OrderCalls.Count(r => r.Method == HttpMethod.Post));

        var fresh = await browser.OpenCheckoutAsync();
        Assert.Equal(2, fresh.Lines.Count);
        Assert.Equal(HttpStatusCode.Created, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping))).StatusCode);
        var placed = PostsFor(second.Id);
        Assert.NotEqual(firstKey, Assert.Single(placed).IdempotencyKey);
    }

    [Fact]
    public async Task SubmittingWithoutLoadingTheCheckoutPage_IsTheCartChangedMessage_AndNothingIsSent()
    {
        var item = factory.Inventory.Add("Spokeshave Blade", 7m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));

        var response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(PostsFor(item.Id));
    }

    /// <summary>A product that vanished before the page loaded: the summary shows it as
    /// unavailable and takes no snapshot, so a submit is refused without calling Orders.Api.</summary>
    [Fact]
    public async Task AnUnavailableItemAtPageLoad_TakesNoSnapshot_AndASubmitSendsNothing()
    {
        var item = factory.Inventory.Add("Discontinued Rasp", 11m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        factory.Inventory.Products.TryRemove(item.Id, out _);

        var page = await browser.OpenCheckoutAsync();
        var response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));

        Assert.Equal(item.Id, Assert.Single(page.Unavailable));
        Assert.Empty(page.Lines);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(PostsFor(item.Id));
    }

    [Fact]
    public async Task TheCheckoutPage_LoadsItsSummaryFromTheSnapshot()
    {
        var script = await factory.CreateClient().GetStringAsync("/js/checkout.js");

        Assert.Contains("/api/checkout/summary", script, StringComparison.Ordinal);
        Assert.DoesNotContain("api.get('/api/cart')", script, StringComparison.Ordinal);
        Assert.Contains("/problems/cart-changed", script, StringComparison.Ordinal);
    }

    private int InventoryProductReads() =>
        factory.Inventory.Requests.Count(r => r.PathAndQuery.StartsWith("/v1/products/", StringComparison.Ordinal));

    private List<SeenRequest> PostsFor(Guid productId) =>
        factory.Orders.OrderCalls
            .Where(r => r.Method == HttpMethod.Post && r.Body.Contains(productId.ToString(), StringComparison.OrdinalIgnoreCase))
            .ToList();
}
