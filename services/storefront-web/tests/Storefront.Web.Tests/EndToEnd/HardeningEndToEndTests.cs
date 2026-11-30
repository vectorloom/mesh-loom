using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeshLoom.Testing;
using Orders.Contracts;

namespace Storefront.Web.Tests.EndToEnd;

/// <summary>
/// Milestone 6b against the running compose stack (MESHLOOM_E2E=1), in the Storefront's E2E
/// collection, so it holds the shared E2E lock. Orders.Api is called directly as the B2B partner
/// client "partner-storefront" (PARTNER_CLIENT_SECRET from infra/.env), a different client from the
/// Storefront's own "storefront-web". Every test uses a fresh customer and asserts only on its own
/// orders.
/// </summary>
public sealed partial class StorefrontEndToEndTests
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    [E2EFact]
    public async Task TheSameIdempotencyKeyTwice_PlacesOneOrder_AndTheSecondResponseReplaysTheFirst()
    {
        using var partner = await PartnerClientAsync();
        var customer = $"e2e-idem-{Guid.NewGuid():N}";
        var request = await OneLineOrderAsync(customer);
        var key = Guid.NewGuid().ToString();

        using var first = await PostOrderAsync(partner, request, key);
        using var second = await PostOrderAsync(partner, request, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", Assert.Single(second.Headers.GetValues("Idempotent-Replayed")));
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.Equal(firstBody, await second.Content.ReadAsStringAsync());
        Assert.Equal(first.Headers.Location, second.Headers.Location);

        var orderId = JsonDocument.Parse(firstBody).RootElement.GetProperty("orderId").GetGuid();
        var mine = await partner.GetFromJsonAsync<OrderListResponse>($"/v1/orders?customerId={customer}");
        Assert.Equal(orderId, Assert.Single(mine!.Items).OrderId);
        output.WriteLine($"Order {orderId} placed once for key {key}; the repeat was replayed.");
    }

    /// <summary>A double click on "Place order": both POSTs carry the checkout attempt's key, so
    /// one order results. Whichever click Orders.Api answers second gets it replayed; if the first
    /// click has already emptied the cart, the second is a 422 "cart is empty" instead. Either way,
    /// one order.</summary>
    [E2EFact]
    public async Task ADoubleClickedCheckout_PlacesOneOrder()
    {
        using var customer = new BrowserSession();
        await customer.RegisterAsync();
        var cheap = (await InStockAsync()).Last(p => p.Price <= 100m && p.Stock >= 5);
        await customer.AddToCartAsync(cheap.Id, 1);

        var clicks = await customer.DoubleClickCheckoutAsync();

        var placed = clicks.Where(c => c.Status == HttpStatusCode.Created).Select(c => c.Body.GetProperty("orderId").GetGuid()).ToList();
        Assert.NotEmpty(placed);
        Assert.Single(placed.Distinct());
        Assert.All(clicks.Where(c => c.Status != HttpStatusCode.Created), c => Assert.Equal(HttpStatusCode.UnprocessableEntity, c.Status));
        var mine = (await customer.GetJsonAsync("/api/orders")).GetProperty("items").EnumerateArray().Select(o => o.GetProperty("orderId").GetGuid()).ToList();
        Assert.Equal(placed[0], Assert.Single(mine));
        output.WriteLine($"Double click: {string.Join(", ", clicks.Select(c => (int)c.Status))}; one order {placed[0]}.");
    }

    [E2EFact]
    public async Task ATamperedPrice_IsRefusedWith409_AndNoOrderIsPlaced_AndTheKeyStillWorksOnceFixed()
    {
        using var partner = await PartnerClientAsync();
        var customer = $"e2e-price-{Guid.NewGuid():N}";
        var honest = await OneLineOrderAsync(customer);
        var line = honest.Items[0];
        var tampered = honest with { Items = [line with { UnitPrice = Math.Max(0.01m, line.UnitPrice - 1m) }] };
        var key = Guid.NewGuid().ToString();

        using var refused = await PostOrderAsync(partner, tampered, key);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OrderProblemTypes.PriceChanged, problem.GetProperty("type").GetString());
        var change = Assert.Single(problem.GetProperty(OrderProblemExtensions.PriceChanges).Deserialize<List<PriceChange>>(JsonSerializerOptions.Web)!);
        Assert.Equal(line.ProductId, change.ProductId);
        Assert.Equal(line.UnitPrice, change.CurrentPrice);
        Assert.Equal(0, (await partner.GetFromJsonAsync<OrderListResponse>($"/v1/orders?customerId={customer}"))!.TotalCount);

        // The refusal wasn't stored under the key: the honest order goes through with it.
        using var placed = await PostOrderAsync(partner, honest, key);
        Assert.Equal(HttpStatusCode.Created, placed.StatusCode);
        Assert.False(placed.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(1, (await partner.GetFromJsonAsync<OrderListResponse>($"/v1/orders?customerId={customer}"))!.TotalCount);
    }

    [E2EFact]
    public async Task ASecondPartnerClient_CannotReadTheStorefrontsOrder()
    {
        using var customer = new BrowserSession();
        await customer.RegisterAsync();
        var cheap = (await InStockAsync()).Last(p => p.Price <= 100m && p.Stock >= 5);
        await customer.AddToCartAsync(cheap.Id, 1);
        var orderId = await customer.CheckoutAsync();
        using var partner = await PartnerClientAsync();

        using var asPartner = await partner.GetAsync($"/v1/orders/{orderId}");
        using var missing = await partner.GetAsync($"/v1/orders/{Guid.NewGuid()}");

        // The Storefront (client storefront-web) reads it; partner-storefront gets the same 404 as
        // for an order that doesn't exist, not a 403.
        Assert.Equal(orderId, (await customer.GetJsonAsync($"/api/orders/{orderId}")).GetProperty("orderId").GetGuid());
        Assert.Equal(HttpStatusCode.NotFound, asPartner.StatusCode);
        Assert.Equal(
            (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString(),
            (await asPartner.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
    }

    /// <summary>Orders.Api as the partner client, with a client-credentials token.</summary>
    private static async Task<HttpClient> PartnerClientAsync()
    {
        var client = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("MESHLOOM_E2E_ORDERS_URL") ?? "http://localhost:5106") };
        using var token = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "partner-storefront",
            ["client_secret"] = E2ESecrets.Get("PARTNER_CLIENT_SECRET"),
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        var accessToken = (await token.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    /// <summary>One of a cheap, stocked product at its current price, for <paramref name="customer"/>
    /// (a new customer, so under 1000 it isn't held for review).</summary>
    private static async Task<CreateOrderRequest> OneLineOrderAsync(string customer)
    {
        var cheap = (await InStockAsync()).Last(p => p.Price <= 100m && p.Stock >= 5);
        return new CreateOrderRequest(
            customer,
            [new CreateOrderLineItemRequest(cheap.Id, 1, cheap.Price)],
            "pm_test_visa",
            new ShippingDetails("E2E Partner", "1 Partner Way, Springfield"));
    }

    private static async Task<HttpResponseMessage> PostOrderAsync(HttpClient partner, CreateOrderRequest request, string key)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/orders") { Content = JsonContent.Create(request) };
        message.Headers.Add(IdempotencyKeyHeader, key);
        return await partner.SendAsync(message);
    }

    private sealed partial class BrowserSession
    {
        /// <summary>The checkout page, then "Place order" twice at once, as a double click sends
        /// it: the same session, the same antiforgery token, two concurrent POSTs.</summary>
        public async Task<IReadOnlyList<(HttpStatusCode Status, JsonElement Body)>> DoubleClickCheckoutAsync()
        {
            var page = await Http.GetStringAsync("/checkout");
            var csrf = MetaToken().Match(page).Groups[1].Value;
            await GetJsonAsync("/api/checkout/summary");

            async Task<(HttpStatusCode, JsonElement)> ClickAsync()
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/checkout")
                {
                    Content = JsonContent.Create(new
                    {
                        paymentMethodToken = "pm_test_visa",
                        shipping = new { recipientName = "E2E Tester", address = "1 Test Lane, Springfield" },
                    }),
                };
                request.Headers.Add("X-CSRF-TOKEN", csrf);
                using var response = await Http.SendAsync(request);
                return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
            }

            return await Task.WhenAll(ClickAsync(), ClickAsync());
        }
    }
}
