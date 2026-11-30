using System.Net;
using System.Net.Http.Json;
using Storefront.Web.Api;
using Storefront.Web.Tests.Support;

namespace Storefront.Web.Tests;

/// <summary>Checkout (server-side prices, the user as CustomerId, the payment allow-list, token
/// hygiene) and the order pages' ownership check.</summary>
public sealed class CheckoutAndOrdersTests(StorefrontFactory factory) : IClassFixture<StorefrontFactory>
{
    private static readonly ShippingForm Shipping = new("Ada Lovelace", "1 Analytical Engine Way, London");

    /// <summary>Milestone 6b part 5: the order is placed at the prices the checkout page showed
    /// (read from Inventory.Api when it loaded), never the cart's and never the browser's, without
    /// reading Inventory.Api again at submit.</summary>
    [Fact]
    public async Task Checkout_UsesThePricesThePageShowed_TheUsersId_AndClearsTheCart()
    {
        var drill = factory.Inventory.Add("Drill", 80m);
        using var browser = factory.Browser();
        var email = await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(drill.Id, 2));

        // The price moved after it went into the cart, before the checkout page loaded: the page
        // shows 95, and the browser then claims yet another price, which is ignored.
        factory.Inventory.SetPrice(drill.Id, 95m);
        Assert.Equal(95m, Assert.Single((await browser.OpenCheckoutAsync()).Lines).UnitPrice);
        var inventoryReadsBefore = factory.Inventory.Requests.Count(r => r.PathAndQuery.StartsWith("/v1/products/", StringComparison.Ordinal));
        var response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new
        {
            paymentMethodToken = "pm_test_visa",
            shipping = Shipping,
            customerId = "someone-else",
            items = new[] { new { productId = drill.Id, quantity = 2, unitPrice = 0.01m } },
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(inventoryReadsBefore, factory.Inventory.Requests.Count(r => r.PathAndQuery.StartsWith("/v1/products/", StringComparison.Ordinal)));
        var result = await response.Content.ReadFromJsonAsync<CheckoutResult>();
        Assert.Equal($"/orders/{result!.OrderId}", response.Headers.Location?.ToString());

        var placed = Assert.Single(factory.Orders.Placed, p => p.Items.Any(i => i.ProductId == drill.Id));
        Assert.Equal(await factory.UserIdAsync(email), placed.CustomerId);
        var line = Assert.Single(placed.Items);
        Assert.Equal(95m, line.UnitPrice);
        Assert.Equal(2, line.Quantity);
        Assert.Equal("pm_test_visa", placed.PaymentMethodToken);
        Assert.Equal(Shipping.RecipientName, placed.Shipping.RecipientName);

        Assert.Empty((await browser.Http.GetFromJsonAsync<CartView>("/api/cart"))!.Lines);
    }

    [Theory]
    [InlineData("4242424242424242")]
    [InlineData("pm_live_visa")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Checkout_RejectsATokenOutsideTheAllowList_AndPlacesNothing(string? token)
    {
        var item = factory.Inventory.Add("Sander", 40m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        await browser.OpenCheckoutAsync();
        var placedBefore = factory.Orders.Placed.Count;

        var response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest(token, Shipping));

        await ProductsAndCartTests.AssertFieldErrorAsync(response, "paymentMethodToken");
        Assert.Equal(placedBefore, factory.Orders.Placed.Count);
        Assert.Single((await browser.Http.GetFromJsonAsync<CartView>("/api/cart"))!.Lines);
    }

    [Fact]
    public async Task Checkout_ValidatesTheShippingForm_PerField()
    {
        var item = factory.Inventory.Add("Router", 60m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        await browser.OpenCheckoutAsync();

        var response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_amex", new ShippingForm("  ", new string('x', 501))));

        await ProductsAndCartTests.AssertFieldErrorAsync(response, "shipping.recipientName");
        response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_amex", new ShippingForm("  ", new string('x', 501))));
        await ProductsAndCartTests.AssertFieldErrorAsync(response, "shipping.address");
    }

    [Fact]
    public async Task Checkout_NeverLogsTheTokenUnmasked()
    {
        var item = factory.Inventory.Add("Grinder", 70m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        await browser.OpenCheckoutAsync();

        var response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_mastercard", Shipping));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        // A failing checkout logs too (downstream 503 on every attempt, retries included).
        factory.Orders.Override = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        try
        {
            await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
            await browser.OpenCheckoutAsync();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_mastercard", Shipping))).StatusCode);
        }
        finally
        {
            factory.Orders.Override = null;
        }

        var logs = factory.Logs.Entries;
        var masked = Checkout.TestPaymentTokens.Mask("pm_test_mastercard");
        Assert.Equal("**************card", masked);
        Assert.True(
            logs.Any(e => e.Message.Contains("Placed order", StringComparison.Ordinal) && e.Message.Contains(masked, StringComparison.Ordinal)),
            $"{logs.Count} entries; 'Placed' ones: " + string.Join(" | ", logs.Where(e => e.Message.Contains("Placed", StringComparison.Ordinal)).Select(e => e.Message)));
        Assert.DoesNotContain(logs, e => $"{e.Message} {e.Exception} {e.Properties}".Contains("pm_test_mastercard", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, e => $"{e.Message} {e.Exception} {e.Properties}".Contains("pm_test_master", StringComparison.Ordinal));
    }

    /// <summary>
    /// The Milestone 6 part 0 guard, turned around by Milestone 6b part 3 (docs/architecture.md
    /// section 18): POST /v1/orders used to be sent exactly once because it had no idempotency key.
    /// Now it always carries the checkout attempt's Idempotency-Key, so the pipeline retries it like
    /// any call, every attempt with the same key, and a 503 that clears places one order.
    /// </summary>
    [Fact]
    public async Task Checkout_RetriesThePost_WithTheSameIdempotencyKey()
    {
        var item = factory.Inventory.Add("Jigsaw", 55m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        await browser.OpenCheckoutAsync();
        var postsBefore = factory.Orders.OrderCalls.Count(r => r.Method == HttpMethod.Post);
        var placedBefore = factory.Orders.Placed.Count;
        var attempts = 0;
        factory.Orders.Override = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders" && Interlocked.Increment(ref attempts) == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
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

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var posts = factory.Orders.OrderCalls.Where(r => r.Method == HttpMethod.Post).Skip(postsBefore).ToList();
        Assert.Equal(2, posts.Count);
        Assert.NotNull(posts[0].IdempotencyKey);
        Assert.Equal(posts[0].IdempotencyKey, posts[1].IdempotencyKey);
        Assert.Equal(posts[0].Body, posts[1].Body); // the same request, resent by the pipeline
        Assert.Equal(placedBefore + 1, factory.Orders.Placed.Count);
    }

    /// <summary>Milestone 7: the gateway's rate limit (a 429 with Retry-After: 60, far longer than
    /// OrdersApi:MaxRetryAfter) reaches the customer as "we're busy", with Retry-After, straight away:
    /// the pipeline doesn't wait 60 s, and the answer comes well inside the Orders client's total
    /// timeout (3 s in these tests). Nothing was placed and the attempt keeps its key, so trying
    /// again sends the SAME Idempotency-Key.</summary>
    [Fact]
    public async Task Checkout_RateLimitedByTheGateway_IsTheBusyProblem_AndTheNextTryUsesTheSameKey()
    {
        var item = factory.Inventory.Add("Bench vise", 65m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        await browser.OpenCheckoutAsync();
        var postsBefore = factory.Orders.OrderCalls.Count(r => r.Method == HttpMethod.Post);
        var placedBefore = factory.Orders.Placed.Count;

        factory.Orders.Override = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders" ? TooManyRequests(TimeSpan.FromSeconds(60)) : null;
        HttpResponseMessage limited;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            limited = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));
        }
        finally
        {
            factory.Orders.Override = null;
        }

        var again = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));

        var elapsed = clock.Elapsed;
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"The 429 took {elapsed} to come back: the Retry-After was waited out.");
        var problem = await limited.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("We're busy right now. Please try again in a moment.", problem.GetProperty("title").GetString());
        Assert.Equal(TimeSpan.FromSeconds(60), limited.Headers.RetryAfter?.Delta);
        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        var posts = factory.Orders.OrderCalls.Where(r => r.Method == HttpMethod.Post).Skip(postsBefore).ToList();
        Assert.Equal(2, posts.Count); // the long Retry-After wasn't waited out: one POST, then the customer's retry
        Assert.NotNull(posts[0].IdempotencyKey);
        Assert.Equal(posts[0].IdempotencyKey, posts[1].IdempotencyKey);
        Assert.Equal(placedBefore + 1, factory.Orders.Placed.Count);
    }

    /// <summary>Milestone 7: a 429 with a short Retry-After is retried by the pipeline after that
    /// wait, inside the Orders client's time budget, with the same Idempotency-Key.</summary>
    [Fact]
    public async Task Checkout_A429WithAShortRetryAfter_IsRetried_WithTheSameIdempotencyKey()
    {
        var item = factory.Inventory.Add("Clamp", 12m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        await browser.OpenCheckoutAsync();
        var postsBefore = factory.Orders.OrderCalls.Count(r => r.Method == HttpMethod.Post);
        var attempts = 0;
        factory.Orders.Override = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders" && Interlocked.Increment(ref attempts) == 1
            ? TooManyRequests(TimeSpan.FromSeconds(1))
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

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var posts = factory.Orders.OrderCalls.Where(r => r.Method == HttpMethod.Post).Skip(postsBefore).ToList();
        Assert.Equal(2, posts.Count);
        Assert.Equal(posts[0].IdempotencyKey, posts[1].IdempotencyKey);
        Assert.Equal(posts[0].Body, posts[1].Body);
    }

    private static HttpResponseMessage TooManyRequests(TimeSpan retryAfter)
    {
        var response = FakeApi.Problem(HttpStatusCode.TooManyRequests, "Too many requests.", "This client's request limit was reached.");
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter);
        return response;
    }

    [Fact]
    public async Task Checkout_WithAnEmptyCart_Is422()
    {
        using var browser = factory.Browser();
        await browser.RegisterAsync();

        var response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    /// <summary>The product vanished after the checkout page loaded: Orders.Api (here its fake)
    /// refuses the unknown product. CheckoutSnapshotTests covers a page that loads after it
    /// vanished.</summary>
    [Fact]
    public async Task Checkout_WithAnItemInventoryNoLongerKnows_Is422_AndPlacesNothing()
    {
        var item = factory.Inventory.Add("Withdrawn", 5m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        await browser.OpenCheckoutAsync();
        factory.Inventory.Products.TryRemove(item.Id, out _);
        var placedBefore = factory.Orders.Placed.Count;

        var response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(placedBefore, factory.Orders.Placed.Count);
    }

    [Fact]
    public async Task Checkout_And_OrderPages_RequireSignIn()
    {
        using var browser = factory.Browser();

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", Shipping))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.Http.GetAsync($"/api/orders/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.Http.GetAsync("/api/orders")).StatusCode);

        var page = await browser.Http.GetAsync("/checkout");
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.StartsWith("http://localhost/Account/Login", page.Headers.Location!.ToString());

        // Browsing and the cart stay anonymous.
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/cart")).StatusCode);
    }

    [Fact]
    public async Task AnOrder_IsVisibleToItsCustomer_WithStatusTextReasonAndTracking()
    {
        using var browser = factory.Browser();
        var customerId = await factory.UserIdAsync(await browser.RegisterAsync());
        var shipped = factory.Orders.AddOrder(customerId, "Shipped", trackingNumber: "FSC123");
        var compensated = factory.Orders.AddOrder(customerId, "Compensated", statusReason: "Your payment was declined.");

        var shippedView = await browser.Http.GetFromJsonAsync<OrderView>($"/api/orders/{shipped.OrderId}");
        var compensatedView = await browser.Http.GetFromJsonAsync<OrderView>($"/api/orders/{compensated.OrderId}");

        Assert.Equal("FSC123", shippedView!.TrackingNumber);
        Assert.Equal(3, shippedView.Step);
        Assert.False(shippedView.IsTerminal);
        Assert.True(compensatedView!.IsTerminal);
        Assert.True(compensatedView.IsProblem);
        Assert.Equal("Your payment was declined.", compensatedView.StatusReason);
        Assert.Contains("reversed any charge and stock hold", compensatedView.StatusText);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync($"/orders/{shipped.OrderId}")).StatusCode);
    }

    [Fact]
    public async Task AnotherCustomersOrder_IsNotFound_ExactlyLikeAMissingOne()
    {
        var someoneElses = factory.Orders.AddOrder("another-customer-id", "Completed", trackingNumber: "FSC999");
        using var browser = factory.Browser();
        await browser.RegisterAsync();

        var theirs = await browser.Http.GetAsync($"/api/orders/{someoneElses.OrderId}");
        var missing = await browser.Http.GetAsync($"/api/orders/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, theirs.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var body = await theirs.Content.ReadAsStringAsync();
        Assert.DoesNotContain("FSC999", body);
        Assert.DoesNotContain("another-customer-id", body);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.Http.GetAsync($"/orders/{someoneElses.OrderId}")).StatusCode);
    }

    [Fact]
    public async Task MyOrders_AsksForTheSignedInCustomersOrdersOnly()
    {
        using var browser = factory.Browser();
        var customerId = await factory.UserIdAsync(await browser.RegisterAsync());
        var mine = factory.Orders.AddOrder(customerId, "Completed");
        factory.Orders.AddOrder("someone-else", "Completed");

        var list = await browser.Http.GetFromJsonAsync<OrderListView>("/api/orders");

        Assert.Equal(mine.OrderId, Assert.Single(list!.Items).OrderId);
        Assert.Contains(factory.Orders.Requests, r => r.PathAndQuery == $"/v1/orders?customerId={customerId}&skip=0&take=10");
    }
}
