using System.Net;
using System.Net.Http.Json;
using Orders.Contracts;
using Storefront.Web.Api;
using Storefront.Web.Tests.Support;

namespace Storefront.Web.Tests;

/// <summary>
/// Milestone 6b part 3: every checkout attempt sends one Idempotency-Key (kept in the session from
/// the checkout page until the order is confirmed), and POST /v1/orders is retried with it. A
/// double click, a lost response and a timed-out attempt each place one order.
/// </summary>
public sealed class CheckoutIdempotencyTests(StorefrontFactory factory) : IClassFixture<StorefrontFactory>
{
    private static readonly ShippingForm Shipping = new("Ada Lovelace", "1 Analytical Engine Way, London");

    [Fact]
    public async Task ADoubleClick_PlacesOneOrder_AndBothClicksGetIt()
    {
        var item = factory.Inventory.Add("Planer", 120m);
        using var browser = await ShopperWithCartAsync(item.Id);
        var placedBefore = factory.Orders.Placed.Count;
        // Both clicks must be in flight at Orders.Api together (as a real double click is), so
        // neither has cleared the cart before the other read it.
        factory.Orders.DelayFor = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders" ? TimeSpan.FromMilliseconds(400) : TimeSpan.Zero;
        HttpResponseMessage[] clicks;
        try
        {
            clicks = await Task.WhenAll(
                browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping)),
                browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping)));
        }
        finally
        {
            factory.Orders.DelayFor = null;
        }

        Assert.All(clicks, c => Assert.Equal(HttpStatusCode.Created, c.StatusCode));
        var results = await Task.WhenAll(clicks.Select(c => c.Content.ReadFromJsonAsync<CheckoutResult>()));
        Assert.Equal(results[0]!.OrderId, results[1]!.OrderId);
        Assert.Equal(placedBefore + 1, factory.Orders.Placed.Count);
        var keys = PostsFor(item.Id).Select(r => r.IdempotencyKey).Distinct().ToList();
        Assert.NotNull(Assert.Single(keys));
    }

    /// <summary>Orders.Api placed the order but the answer never arrived (a 504 from in between):
    /// the pipeline's retry carries the same key and gets that order back.</summary>
    [Fact]
    public async Task ALostResponse_IsRetriedWithTheSameKey_AndPlacesOneOrder()
    {
        var item = factory.Inventory.Add("Chisel", 18m);
        using var browser = await ShopperWithCartAsync(item.Id);
        var placedBefore = factory.Orders.Placed.Count;
        var attempts = 0;
        factory.Orders.Override = r =>
        {
            if (r.Method != HttpMethod.Post || r.PathAndQuery != "/v1/orders" || Interlocked.Increment(ref attempts) != 1)
            {
                return null;
            }

            factory.Orders.PlaceOrReplay(r).Dispose();
            return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
        };
        HttpResponseMessage response;
        try
        {
            response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));
        }
        finally
        {
            factory.Orders.Override = null;
        }

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(placedBefore + 1, factory.Orders.Placed.Count);
        var posts = PostsFor(item.Id);
        Assert.Equal(2, posts.Count);
        Assert.Equal(posts[0].IdempotencyKey, posts[1].IdempotencyKey);
        var placed = factory.Orders.ByIdempotencyKey[posts[0].IdempotencyKey!];
        Assert.Equal(placed.OrderId, (await response.Content.ReadFromJsonAsync<CheckoutResult>())!.OrderId);
    }

    [Fact]
    public async Task AnAttemptThatTimesOut_IsRetriedWithTheSameKey()
    {
        var item = factory.Inventory.Add("Rasp", 22m);
        using var browser = await ShopperWithCartAsync(item.Id);
        var placedBefore = factory.Orders.Placed.Count;
        var attempts = 0;
        // Longer than the factory's 1 s attempt timeout, for the first attempt only.
        factory.Orders.DelayFor = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders" && Interlocked.Increment(ref attempts) == 1
            ? TimeSpan.FromSeconds(2)
            : TimeSpan.Zero;
        HttpResponseMessage response;
        try
        {
            response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));
        }
        finally
        {
            factory.Orders.DelayFor = null;
        }

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(placedBefore + 1, factory.Orders.Placed.Count);
        var posts = PostsFor(item.Id);
        Assert.Equal(2, posts.Count);
        Assert.Equal(posts[0].IdempotencyKey, posts[1].IdempotencyKey);
    }

    [Fact]
    public async Task AConfirmedOrder_EndsTheAttempt_SoTheNextCheckoutHasANewKey()
    {
        var first = factory.Inventory.Add("Awl", 6m);
        var second = factory.Inventory.Add("Gouge", 14m);
        using var browser = await ShopperWithCartAsync(first.Id);
        Assert.Equal(HttpStatusCode.Created, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping))).StatusCode);

        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(second.Id, 1));
        await browser.Http.GetStringAsync("/checkout");
        Assert.Equal(HttpStatusCode.Created, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping))).StatusCode);

        Assert.NotEqual(Assert.Single(PostsFor(first.Id)).IdempotencyKey, Assert.Single(PostsFor(second.Id)).IdempotencyKey);
    }

    /// <summary>Orders.Api stores no refusal, so the fixed cart goes with the same key.</summary>
    [Fact]
    public async Task ARefusedAttempt_KeepsItsKey_ForTheRetry()
    {
        var item = factory.Inventory.Add("Mallet", 25m);
        using var browser = await ShopperWithCartAsync(item.Id);
        var attempts = 0;
        factory.Orders.Override = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders" && Interlocked.Increment(ref attempts) == 1
            ? FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "Unknown product.", "internal-detail")
            : null;
        try
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping))).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping))).StatusCode);
        }
        finally
        {
            factory.Orders.Override = null;
        }

        var keys = PostsFor(item.Id).Select(r => r.IdempotencyKey).ToList();
        Assert.Equal(2, keys.Count);
        Assert.Equal(keys[0], keys[1]);
    }

    /// <summary>The key already placed an order for a different request (an earlier attempt went
    /// through unseen, then the cart changed): the customer is told to check their orders, and the
    /// next attempt gets a new key.</summary>
    [Fact]
    public async Task AKeyAlreadyUsedForAnotherOrder_IsAFriendlyWarning_AndTheNextAttemptHasANewKey()
    {
        var item = factory.Inventory.Add("Spokeshave", 33m);
        using var browser = await ShopperWithCartAsync(item.Id);
        var attempts = 0;
        factory.Orders.Override = r =>
        {
            if (r.Method != HttpMethod.Post || r.PathAndQuery != "/v1/orders" || Interlocked.Increment(ref attempts) != 1)
            {
                return null;
            }

            var reused = FakeApi.Json(HttpStatusCode.UnprocessableEntity, new Dictionary<string, object?>
            {
                ["type"] = OrderProblemTypes.IdempotencyKeyReused,
                ["title"] = "Idempotency-Key reused.",
                ["status"] = 422,
                ["detail"] = "internal-detail",
            });
            reused.Content.Headers.ContentType = new("application/problem+json");
            return reused;
        };
        HttpResponseMessage warned;
        try
        {
            warned = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));
        }
        finally
        {
            factory.Orders.Override = null;
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, warned.StatusCode);
        var body = await warned.Content.ReadAsStringAsync();
        Assert.Contains("check My orders", body, StringComparison.Ordinal);
        Assert.DoesNotContain("internal-detail", body, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Created, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping))).StatusCode);
        var keys = PostsFor(item.Id).Select(r => r.IdempotencyKey).ToList();
        Assert.Equal(2, keys.Count);
        Assert.NotEqual(keys[0], keys[1]);
    }

    /// <summary>A registered shopper with <paramref name="productId"/> in the cart, on the checkout
    /// page (which starts the attempt).</summary>
    private async Task<StoreBrowser> ShopperWithCartAsync(Guid productId)
    {
        var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(productId, 1));
        await browser.Http.GetStringAsync("/checkout");
        return browser;
    }

    /// <summary>This test's POST /v1/orders calls (by the product in the body: the factory is
    /// shared by the class's tests).</summary>
    private List<SeenRequest> PostsFor(Guid productId) =>
        factory.Orders.OrderCalls
            .Where(r => r.Method == HttpMethod.Post && r.Body.Contains(productId.ToString(), StringComparison.OrdinalIgnoreCase))
            .ToList();
}
