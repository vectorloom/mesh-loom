using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MeshLoom.Testing;

namespace Storefront.Web.Tests.EndToEnd;

/// <summary>Every E2E class here shares the compose stack; the collection fixture holds the
/// cross-process E2E lock (EndToEndSupport.cs), so no other E2E run overlaps it.</summary>
[CollectionDefinition(Name)]
public sealed class StorefrontEndToEndCollection : ICollectionFixture<E2ELockFixture>
{
    public const string Name = "Storefront end-to-end against compose";
}

/// <summary>
/// The Storefront end to end against the running compose stack (MESHLOOM_E2E=1), driven over HTTP
/// the way a browser drives it: a cookie jar, the antiforgery token from the rendered page, and
/// the same /api calls the Vue code makes. Everything goes through the Storefront; Inventory.Api's
/// open product list is read only to pick products with enough stock, which the Storefront
/// deliberately doesn't show. Each test registers its own fresh customer and asserts on its own
/// orders.
/// </summary>
[Collection(StorefrontEndToEndCollection.Name)]
[Trait("Category", "E2E")]
public sealed partial class StorefrontEndToEndTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly TimeSpan SagaTimeout = TimeSpan.FromSeconds(90);
    private static readonly string[] Terminal = ["Completed", "Failed", "Compensated"];

    [E2EFact]
    public async Task ACustomer_RegistersBrowsesBuys_AndTheOrderCompletesWithATrackingNumber_ThenAnOrderOver5000IsCompensated()
    {
        using var customer = new BrowserSession();
        await customer.RegisterAsync();

        // Browse: the product list, a category, and a page of it.
        var categories = await customer.GetJsonAsync("/api/products/categories");
        var category = categories.EnumerateArray().First().GetString()!;
        var filtered = await customer.GetJsonAsync($"/api/products?category={Uri.EscapeDataString(category)}&page=1");
        Assert.All(filtered.GetProperty("items").EnumerateArray(), p => Assert.Equal(category, p.GetProperty("category").GetString()));

        // A normal order: 2 of something cheap.
        var cheap = (await InStockAsync()).Last(p => p.Price <= 100m && p.Stock >= 5);
        var cart = await customer.AddToCartAsync(cheap.Id, 2);
        Assert.Equal(cheap.Price * 2, cart.GetProperty("total").GetDecimal());
        var orderId = await customer.CheckoutAsync();

        var completed = await customer.WaitForOrderAsync(orderId, Terminal);
        Assert.Equal("Completed", completed.GetProperty("status").GetString());
        Assert.StartsWith("FSC", completed.GetProperty("trackingNumber").GetString());
        Assert.Equal(cheap.Price * 2, completed.GetProperty("total").GetDecimal());
        Assert.Equal(HttpStatusCode.OK, (await customer.Http.GetAsync($"/orders/{orderId}")).StatusCode);

        // The same customer is now a returning one, so an order over 5000 passes the fraud check;
        // FakePaymentGateway always declines it, and the saga compensates.
        foreach (var (product, quantity) in await LinesTotallingOverAsync(5000m))
        {
            await customer.AddToCartAsync(product.Id, quantity);
        }

        var bigOrderId = await customer.CheckoutAsync();
        var compensated = await customer.WaitForOrderAsync(bigOrderId, Terminal);
        Assert.Equal("Compensated", compensated.GetProperty("status").GetString());
        Assert.Equal("Your payment was declined.", compensated.GetProperty("statusReason").GetString());
        Assert.True(compensated.GetProperty("total").GetDecimal() > 5000m);

        // Both are in "my orders".
        var mine = (await customer.GetJsonAsync("/api/orders")).GetProperty("items").EnumerateArray().Select(o => o.GetProperty("orderId").GetGuid()).ToList();
        Assert.Contains(orderId, mine);
        Assert.Contains(bigOrderId, mine);
    }

    [E2EFact]
    public async Task ANewCustomersFirstOrderOver1000_IsHeldForReview()
    {
        using var customer = new BrowserSession();
        await customer.RegisterAsync();
        foreach (var (product, quantity) in await LinesTotallingOverAsync(1000m))
        {
            await customer.AddToCartAsync(product.Id, quantity);
        }

        var orderId = await customer.CheckoutAsync();

        var order = await customer.WaitForOrderAsync(orderId, ["PendingReview", .. Terminal]);
        Assert.Equal("PendingReview", order.GetProperty("status").GetString());
        Assert.Contains("held for a quick manual review", order.GetProperty("statusText").GetString());
        Assert.False(order.GetProperty("isTerminal").GetBoolean());
    }

    [E2EFact]
    public async Task AnotherCustomersOrder_IsNotFound()
    {
        using var owner = new BrowserSession();
        await owner.RegisterAsync();
        var cheap = (await InStockAsync()).Last(p => p.Price <= 100m && p.Stock >= 5);
        await owner.AddToCartAsync(cheap.Id, 1);
        var orderId = await owner.CheckoutAsync();

        using var stranger = new BrowserSession();
        await stranger.RegisterAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Http.GetAsync($"/api/orders/{orderId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Http.GetAsync($"/orders/{orderId}")).StatusCode);
    }

    private sealed record StockedProduct(Guid Id, decimal Price, int Stock);

    /// <summary>Inventory.Api's open product list (stock levels the Storefront doesn't show).</summary>
    private static async Task<List<StockedProduct>> InStockAsync()
    {
        using var inventory = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("MESHLOOM_E2E_INVENTORY_URL") ?? "http://localhost:5101") };
        var page = await inventory.GetFromJsonAsync<JsonElement>("/v1/products?take=100");
        return page.GetProperty("items").EnumerateArray()
            .Select(p => new StockedProduct(p.GetProperty("id").GetGuid(), p.GetProperty("price").GetDecimal(), p.GetProperty("stockLevel").GetInt32()))
            .Where(p => p.Stock > 0)
            .OrderByDescending(p => p.Price)
            .ToList();
    }

    /// <summary>Cart lines (at most 10 of a product, within its stock) adding up to more than
    /// <paramref name="threshold"/>, priciest first.</summary>
    private static async Task<List<(StockedProduct Product, int Quantity)>> LinesTotallingOverAsync(decimal threshold)
    {
        var lines = new List<(StockedProduct, int)>();
        var total = 0m;
        foreach (var product in await InStockAsync())
        {
            var quantity = Math.Min(10, product.Stock - 1);
            if (quantity < 1)
            {
                continue;
            }

            var needed = (int)Math.Floor((threshold - total) / product.Price) + 1;
            quantity = Math.Min(quantity, needed);
            lines.Add((product, quantity));
            total += product.Price * quantity;
            if (total > threshold)
            {
                return lines;
            }
        }

        throw new InvalidOperationException($"Not enough stock in the catalogue for an order over {threshold}.");
    }

    /// <summary>One browser: a cookie jar and the antiforgery token its pages render.</summary>
    private sealed partial class BrowserSession : IDisposable
    {
        public BrowserSession()
        {
            Http = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(Environment.GetEnvironmentVariable("MESHLOOM_E2E_STOREFRONT_URL") ?? "http://localhost:5112"),
            };
        }

        public HttpClient Http { get; }

        public async Task RegisterAsync()
        {
            var page = await Http.GetStringAsync("/Account/Register");
            var response = await Http.PostAsync("/Account/Register", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = $"e2e-{Guid.NewGuid():N}@example.test",
                ["Password"] = "passw0rd1",
                ["ConfirmPassword"] = "passw0rd1",
                ["__RequestVerificationToken"] = FormToken().Match(page).Groups[1].Value,
            }));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }

        public async Task<JsonElement> GetJsonAsync(string url)
        {
            using var response = await Http.GetAsync(url);
            Assert.True(response.IsSuccessStatusCode, $"GET {url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public async Task<JsonElement> AddToCartAsync(Guid productId, int quantity) =>
            await SendAsync(HttpMethod.Post, "/api/cart/items", new { productId, quantity }, HttpStatusCode.OK);

        /// <param name="traceParent">Milestone 6: sent with the checkout request, so the test
        /// knows the order's TraceId (the Storefront accepts incoming trace context locally).</param>
        public async Task<Guid> CheckoutAsync(string? traceParent = null)
        {
            // The checkout page renders the token the Vue code sends, like a real visit, and the
            // Vue code loads the summary, the snapshot whose prices the order is placed at
            // (Milestone 6b part 5).
            var page = await Http.GetAsync("/checkout");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            await GetJsonAsync("/api/checkout/summary");
            var result = await SendAsync(HttpMethod.Post, "/api/checkout", new
            {
                paymentMethodToken = "pm_test_visa",
                shipping = new { recipientName = "E2E Tester", address = "1 Test Lane, Springfield" },
            }, HttpStatusCode.Created, traceParent);
            return result.GetProperty("orderId").GetGuid();
        }

        /// <summary>Polls the order the way the status page does, until one of <paramref name="statuses"/>.</summary>
        public async Task<JsonElement> WaitForOrderAsync(Guid orderId, IReadOnlyCollection<string> statuses)
        {
            var deadline = DateTime.UtcNow + SagaTimeout;
            JsonElement order;
            do
            {
                order = await GetJsonAsync($"/api/orders/{orderId}");
                if (statuses.Contains(order.GetProperty("status").GetString()))
                {
                    return order;
                }

                await Task.Delay(1000);
            }
            while (DateTime.UtcNow < deadline);

            throw new TimeoutException($"Order {orderId} was still {order.GetProperty("status").GetString()} after {SagaTimeout}.");
        }

        public void Dispose() => Http.Dispose();

        private async Task<JsonElement> SendAsync(HttpMethod method, string url, object body, HttpStatusCode expected, string? traceParent = null)
        {
            var page = await Http.GetStringAsync("/cart");
            using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
            request.Headers.Add("X-CSRF-TOKEN", MetaToken().Match(page).Groups[1].Value);
            if (traceParent is not null)
            {
                request.Headers.Add("traceparent", traceParent);
            }

            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == expected, $"{method} {url}: {(int)response.StatusCode} {text}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        [GeneratedRegex("""<meta name="csrf-token" content="([^"]+)" />""")]
        private static partial Regex MetaToken();

        [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
        private static partial Regex FormToken();
    }
}
