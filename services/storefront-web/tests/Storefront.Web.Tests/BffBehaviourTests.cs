using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Storefront.Web.Api;
using Storefront.Web.Orders;
using Storefront.Web.Tests.Support;

namespace Storefront.Web.Tests;

/// <summary>Downstream errors mapped to the BFF's own ProblemDetails, antiforgery, the
/// Storefront's partner token, and health.</summary>
public sealed class BffBehaviourTests(StorefrontFactory factory) : IClassFixture<StorefrontFactory>
{
    private const string InternalDetail = "SqlException: Timeout expired in Inventory.Api at line 42; connection Server=sqlserver";

    [Theory]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict, HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadRequest, HttpStatusCode.BadRequest)]
    public async Task DownstreamProblems_BecomeTheBffsOwnProblem_WithoutTheirDetail(HttpStatusCode downstream, HttpStatusCode expected)
    {
        factory.Inventory.Override = r => r.PathAndQuery.StartsWith("/v1/products?", StringComparison.Ordinal)
            ? FakeApi.Problem(downstream, "Downstream title: " + InternalDetail, InternalDetail)
            : null;
        try
        {
            using var browser = factory.Browser();
            var response = await browser.Http.GetAsync("/api/products");

            Assert.Equal(expected, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("SqlException", body);
            Assert.DoesNotContain("sqlserver", body);
            using var problem = JsonDocument.Parse(body);
            Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("title").GetString()));
        }
        finally
        {
            factory.Inventory.Override = null;
        }
    }

    [Fact]
    public async Task ADownstreamValidationProblem_MapsKnownFieldsToTheForm_InOurOwnWords()
    {
        var item = factory.Inventory.Add("Tape", 4m);
        factory.Orders.Override = r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/orders"
            ? FakeApi.Problem(HttpStatusCode.BadRequest, "One or more validation errors occurred.", InternalDetail, new Dictionary<string, string[]>
            {
                ["Request.Shipping.Address"] = ["'Address' must not exceed 500 characters. " + InternalDetail],
                ["Request.Items[0].UnitPrice"] = ["'Unit Price' must be greater than '0'."],
            })
            : null;
        try
        {
            using var browser = factory.Browser();
            await browser.RegisterAsync();
            await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
            await browser.OpenCheckoutAsync();

            var response = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", new ShippingForm("A", "B")));

            await ProductsAndCartTests.AssertFieldErrorAsync(response, "shipping.address");
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("SqlException", body);
            Assert.DoesNotContain("must not exceed", body);
            Assert.DoesNotContain("UnitPrice", body);
        }
        finally
        {
            factory.Orders.Override = null;
        }
    }

    [Fact]
    public async Task ADownstreamTimeout_Is504()
    {
        factory.Inventory.Delay = TimeSpan.FromSeconds(10);
        try
        {
            using var browser = factory.Browser();
            var response = await browser.Http.GetAsync("/api/products/categories");

            Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }
        finally
        {
            factory.Inventory.Delay = TimeSpan.Zero;
        }
    }

    [Fact]
    public async Task AnUnreachableDownstream_Is503()
    {
        factory.Inventory.Override = _ => throw new HttpRequestException("Connection refused (inventory-api:8080)");
        try
        {
            using var browser = factory.Browser();
            var response = await browser.Http.GetAsync("/api/products");

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.DoesNotContain("inventory-api", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            factory.Inventory.Override = null;
        }
    }

    [Theory]
    [InlineData("POST", "/api/cart/items")]
    [InlineData("PUT", "/api/cart/items/6c9d0c7e-56b4-4f0e-a5e9-3a1f7e3e0f11")]
    [InlineData("DELETE", "/api/cart/items/6c9d0c7e-56b4-4f0e-a5e9-3a1f7e3e0f11")]
    [InlineData("POST", "/api/checkout")]
    public async Task EveryStateChangingEndpoint_RejectsARequestWithoutTheAntiforgeryToken(string method, string url)
    {
        var item = factory.Inventory.Add("Rasp", 6m);
        using var browser = factory.Browser();
        await browser.RegisterAsync();
        var placedBefore = factory.Orders.Placed.Count;

        var response = await browser.SendAsync(new HttpMethod(method), url, new { productId = item.Id, quantity = 1 }, withCsrf: false);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty((await browser.Http.GetFromJsonAsync<CartView>("/api/cart"))!.Lines);
        Assert.Equal(placedBefore, factory.Orders.Placed.Count);
    }

    [Fact]
    public async Task ATokenFromAnotherSession_IsRejectedToo()
    {
        var item = factory.Inventory.Add("File", 6m);
        using var attacker = factory.Browser();
        var foreignToken = await attacker.CsrfTokenAsync();
        using var victim = factory.Browser();
        await victim.RegisterAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/cart/items") { Content = JsonContent.Create(new AddCartItemRequest(item.Id, 1)) };
        request.Headers.Add("X-CSRF-TOKEN", foreignToken);
        var response = await victim.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ThePartnerToken_IsFetchedOnce_ReusedUntilNearExpiry_ThenRefreshed()
    {
        using var browser = factory.Browser();
        var customerId = await factory.UserIdAsync(await browser.RegisterAsync());
        var order = factory.Orders.AddOrder(customerId);
        var before = factory.Orders.TokensIssued;

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync($"/api/orders/{order.OrderId}")).StatusCode);
        }

        Assert.InRange(factory.Orders.TokensIssued - before, 0, 1);
        var afterFirstUse = factory.Orders.TokensIssued;

        // Token lifetime 30 min, refreshed 1 min before expiry: at 29 min 30 s it's replaced.
        factory.Time.Advance(TimeSpan.FromMinutes(29.5));
        await browser.Http.GetAsync($"/api/orders/{order.OrderId}");
        Assert.Equal(afterFirstUse + 1, factory.Orders.TokensIssued);
        Assert.All(factory.Orders.OrderCalls, r => Assert.StartsWith("Bearer token-", r.Authorization));
    }

    [Fact]
    public async Task ARejectedPartnerToken_IsReplaced_AndTheCallRetriedOnce()
    {
        using var browser = factory.Browser();
        var customerId = await factory.UserIdAsync(await browser.RegisterAsync());
        var order = factory.Orders.AddOrder(customerId);
        await browser.Http.GetAsync($"/api/orders/{order.OrderId}");
        var current = factory.Orders.OrderCalls.Last().Authorization!["Bearer ".Length..];

        factory.Orders.RevokedTokens[current] = true; // e.g. Orders.Api restarted with a new key
        var response = await browser.Http.GetAsync($"/api/orders/{order.OrderId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual("Bearer " + current, factory.Orders.OrderCalls.Last().Authorization);
    }

    [Fact]
    public async Task NoTokenKeyOrDownstreamUrl_ReachesTheBrowser()
    {
        var item = factory.Inventory.Add("Awl", 2m);
        using var browser = factory.Browser();
        var customerId = await factory.UserIdAsync(await browser.RegisterAsync());
        var order = factory.Orders.AddOrder(customerId);
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(item.Id, 1));
        await browser.OpenCheckoutAsync();

        var everything = string.Join(
            "\n",
            await browser.Http.GetStringAsync("/"),
            await browser.Http.GetStringAsync("/cart"),
            await browser.Http.GetStringAsync("/checkout"),
            await browser.Http.GetStringAsync($"/orders/{order.OrderId}"),
            await browser.Http.GetStringAsync("/api/cart"),
            await browser.Http.GetStringAsync($"/api/orders/{order.OrderId}"));

        Assert.DoesNotContain("token-", everything);
        Assert.DoesNotContain(FakeOrdersApi.ClientSecret, everything);
        Assert.DoesNotContain("orders.test", everything);
        Assert.DoesNotContain("inventory.test", everything);
    }

    [Fact]
    public async Task Health_IsLive_AndReadyOnlyWhenBothApisAnswer()
    {
        using var browser = factory.Browser();
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/health/ready")).StatusCode);

        factory.Orders.Override = r => r.PathAndQuery == "/health/ready" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        try
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.Http.GetAsync("/health/ready")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/health")).StatusCode);
        }
        finally
        {
            factory.Orders.Override = null;
        }
    }

    /// <summary>Milestone 7: OrdersApi:BaseUrl is the gateway, and the Storefront's readiness asks for
    /// its /health/ready (Orders.Api reachable), not its liveness. Gateway ready -> ready; the gateway
    /// alive but not ready (Orders.Api down) -> the Storefront is not ready either.</summary>
    [Fact]
    public async Task Readiness_FollowsTheGatewaysReadiness_NotItsLiveness()
    {
        using var browser = factory.Browser();
        var before = factory.Orders.Requests.Count;

        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/health/ready")).StatusCode);
        Assert.Contains(factory.Orders.Requests.Skip(before), r => r.PathAndQuery == "/health/ready");
        Assert.DoesNotContain(factory.Orders.Requests.Skip(before), r => r.PathAndQuery == "/health");

        factory.Orders.Override = r => r.PathAndQuery == "/health/ready" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        try
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.Http.GetAsync("/health/ready")).StatusCode);
        }
        finally
        {
            factory.Orders.Override = null;
        }

        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/health/ready")).StatusCode);
    }

    [Theory]
    [InlineData("Pending", false, false, 0)]
    [InlineData("PendingReview", false, false, 0)]
    [InlineData("InventoryReserved", false, false, 1)]
    [InlineData("PaymentCharged", false, false, 2)]
    [InlineData("Shipped", false, false, 3)]
    [InlineData("Completed", true, false, 4)]
    [InlineData("Failed", true, true, 0)]
    [InlineData("Compensated", true, true, 0)]
    public void EveryStatus_HasTextAndAPlaceOnTheProgressBar(string status, bool terminal, bool problem, int step)
    {
        var view = OrderStatusText.ToView(new global::Orders.Contracts.OrderResponse(Guid.NewGuid(), "c", status, 1m, DateTimeOffset.UtcNow, [], null));

        Assert.Equal(terminal, view.IsTerminal);
        Assert.Equal(problem, view.IsProblem);
        Assert.Equal(step, view.Step);
        Assert.DoesNotContain(status, view.StatusText);
    }

    [Fact]
    public void TheReviewAndCompensatedTexts_SayWhatHappened()
    {
        Assert.Contains("held for a quick manual review", OrderStatusText.Text("PendingReview"));
        Assert.Contains("reversed any charge and stock hold", OrderStatusText.Text("Compensated"));
        Assert.Equal("Status: SomethingNew", OrderStatusText.Text("SomethingNew"));
    }
}
