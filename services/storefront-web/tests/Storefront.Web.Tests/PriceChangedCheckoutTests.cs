using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Orders.Contracts;
using Storefront.Web.Api;
using Storefront.Web.Errors;
using Storefront.Web.Tests.Support;

namespace Storefront.Web.Tests;

/// <summary>
/// Milestone 6b: Orders.Api refuses an order whose prices aren't the current ones (a 409 of type
/// price-changed listing each line). The Storefront turns that into its own "prices changed"
/// problem with the product names and the new prices, keeps the cart, and passes none of
/// Orders.Api's text through.
/// </summary>
public sealed class PriceChangedCheckoutTests(StorefrontFactory factory) : IClassFixture<StorefrontFactory>
{
    private static readonly ShippingForm Shipping = new("Ada Lovelace", "1 Analytical Engine Way, London");

    [Fact]
    public async Task APriceChangedRefusal_IsAFriendly409_WithTheNewPrices_AndTheCartIsKept()
    {
        var router = factory.Inventory.Add("Router", 50m);
        var clamp = factory.Inventory.Add("Clamp", 12m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(router.Id, 1));
        await browser.OpenCheckoutAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(clamp.Id, 2));
        await browser.OpenCheckoutAsync();
        factory.Orders.Override = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders"
            ? PriceChangedProblem(new PriceChange(0, router.Id, 50m, 55m))
            : null;
        HttpResponseMessage response;
        try
        {
            response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));
        }
        finally
        {
            factory.Orders.Override = null;
        }

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal(BffProblemException.PriceChangedType, problem.GetProperty("type").GetString());
        Assert.StartsWith("Some prices changed", problem.GetProperty("title").GetString(), StringComparison.Ordinal);
        var change = Assert.Single(problem.GetProperty("priceChanges").Deserialize<List<PriceChangeView>>(JsonSerializerOptions.Web)!);
        Assert.Equal(new PriceChangeView(router.Id, "Router", 50m, 55m), change);

        // Nothing of Orders.Api's own problem reaches the browser.
        Assert.DoesNotContain("internal-detail", body, StringComparison.Ordinal);
        Assert.DoesNotContain(OrderProblemTypes.PriceChanged, body, StringComparison.Ordinal);

        // Kept, so the customer can review it (the cart re-reads the new prices).
        Assert.Equal(2, (await browser.Http.GetFromJsonAsync<CartView>("/api/cart"))!.Lines.Count);
    }

    [Fact]
    public async Task AnyOther409_StaysTheGenericConflict()
    {
        var item = factory.Inventory.Add("Level", 9m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        await browser.OpenCheckoutAsync();
        factory.Orders.Override = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders"
            ? FakeApi.Problem(HttpStatusCode.Conflict, "Order conflict.", "internal-detail")
            : null;
        HttpResponseMessage response;
        try
        {
            response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));
        }
        finally
        {
            factory.Orders.Override = null;
        }

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(problem.TryGetProperty("priceChanges", out _));
        Assert.Equal("That changed while you were working on it. Please try again.", problem.GetProperty("title").GetString());
    }

    [Fact]
    public async Task TheCheckoutPage_HasTheBanner_WithALinkBackToTheCart()
    {
        using var browser = factory.Browser();
        await browser.RegisterAsync();

        var page = await browser.Http.GetStringAsync("/checkout");

        Assert.Contains("id=\"price-changes\"", page, StringComparison.Ordinal);
        Assert.Contains("href=\"/cart\">Review your cart</a>", page, StringComparison.Ordinal);
    }

    private static HttpResponseMessage PriceChangedProblem(params PriceChange[] changes)
    {
        var response = FakeApi.Json(HttpStatusCode.Conflict, new Dictionary<string, object?>
        {
            ["type"] = OrderProblemTypes.PriceChanged,
            ["title"] = "Prices changed.",
            ["status"] = 409,
            ["detail"] = "internal-detail",
            [OrderProblemExtensions.PriceChanges] = changes,
        });
        response.Content.Headers.ContentType = new("application/problem+json");
        return response;
    }
}
