using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeshLoom.Testing;
using Orders.Contracts;

namespace Storefront.Web.Tests.EndToEnd;

/// <summary>
/// Milestone 7 against the running compose stack (MESHLOOM_E2E=1), in the Storefront's E2E
/// collection, so it holds the shared E2E lock: the partner flow through the gateway (token, order,
/// replay, a Location that points at the gateway), /v1/internal blocked at the edge even with the
/// real internal key, and no token refused there. Each test uses a fresh customer and asserts only on
/// its own order. The 429 is proven in Gateway.Tests, never by bursting the shared stack.
/// </summary>
public sealed partial class StorefrontEndToEndTests
{
    private static Uri GatewayUrl => new(Environment.GetEnvironmentVariable("MESHLOOM_E2E_GATEWAY_URL") ?? "http://localhost:5100");

    private static Uri OrdersApiUrl => new(Environment.GetEnvironmentVariable("MESHLOOM_E2E_ORDERS_URL") ?? "http://localhost:5106");

    [E2EFact]
    public async Task APartner_ThroughTheGateway_GetsAToken_PlacesAnOrder_AndAReplayReturnsTheFirstResponse()
    {
        using var partner = await GatewayPartnerClientAsync();
        var request = await OneLineOrderAsync($"e2e-gateway-{Guid.NewGuid():N}");
        var key = Guid.NewGuid().ToString();

        using var first = await PostOrderAsync(partner, request, key);
        using var replay = await PostOrderAsync(partner, request, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotent-Replayed")));
        var body = await first.Content.ReadAsStringAsync();
        Assert.Equal(body, await replay.Content.ReadAsStringAsync());
        var orderId = JsonDocument.Parse(body).RootElement.GetProperty("orderId").GetGuid();

        // The Location points at the gateway: relative (so it resolves against the URL the partner
        // called), never naming Orders.Api's internal host, and it routes back to the order.
        var location = first.Headers.Location!;
        Assert.False(location.IsAbsoluteUri && location.Authority != GatewayUrl.Authority, $"Location {location} doesn't point at the gateway.");
        Assert.DoesNotContain("orders-api", location.ToString(), StringComparison.OrdinalIgnoreCase);
        var resolved = new Uri(GatewayUrl, location);
        Assert.Equal(GatewayUrl.Authority, resolved.Authority);
        Assert.Equal($"/v1/orders/{orderId}", resolved.AbsolutePath);
        Assert.Equal(orderId, (await partner.GetFromJsonAsync<OrderResponse>(resolved))!.OrderId);
        output.WriteLine($"Order {orderId} placed through the gateway; Location {location} -> {resolved}.");
    }

    /// <summary>The internal status endpoint through the gateway, with the REAL internal key, is a
    /// 404 and the order is untouched. The order is held for review (a first-time customer over 1000),
    /// so nothing else moves its status meanwhile, and PendingReview -> Failed is a transition Orders.Api
    /// would accept. The same call straight to Orders.Api then succeeds, which proves the key was real
    /// (and rejects the order, so it doesn't sit in review).</summary>
    [E2EFact]
    public async Task InternalStatus_ThroughTheGateway_Is404_EvenWithTheRealInternalKey_AndTheOrderIsUnchanged()
    {
        var internalKey = E2ESecrets.Get("INTERNAL_API_KEY");
        using var partner = await GatewayPartnerClientAsync();
        var product = (await InStockAsync()).OrderByDescending(p => p.Price).First();
        var quantity = (int)Math.Ceiling(1001m / product.Price);
        var request = new CreateOrderRequest(
            $"e2e-gateway-internal-{Guid.NewGuid():N}",
            [new CreateOrderLineItemRequest(product.Id, quantity, product.Price)],
            "pm_test_visa",
            new ShippingDetails("E2E Partner", "1 Partner Way, Springfield"));
        using var created = await PostOrderAsync(partner, request, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var order = (await created.Content.ReadFromJsonAsync<OrderResponse>())!;
        Assert.Equal("PendingReview", order.Status);

        using var viaGateway = new HttpClient { BaseAddress = GatewayUrl };
        using var blocked = await SendInternalStatusAsync(viaGateway, order.OrderId, internalKey);

        Assert.Equal(HttpStatusCode.NotFound, blocked.StatusCode);
        Assert.Equal("PendingReview", (await partner.GetFromJsonAsync<OrderResponse>($"/v1/orders/{order.OrderId}"))!.Status);

        using var direct = new HttpClient { BaseAddress = OrdersApiUrl };
        using var allowed = await SendInternalStatusAsync(direct, order.OrderId, internalKey);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("Failed", (await partner.GetFromJsonAsync<OrderResponse>($"/v1/orders/{order.OrderId}"))!.Status);
    }

    [E2EFact]
    public async Task NoToken_ThroughTheGateway_Is401()
    {
        using var anonymous = new HttpClient { BaseAddress = GatewayUrl };

        using var post = await anonymous.PostAsJsonAsync("/v1/orders", await OneLineOrderAsync($"e2e-gateway-anon-{Guid.NewGuid():N}"));
        using var read = await anonymous.GetAsync($"/v1/orders/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
        Assert.Equal("application/problem+json", post.Content.Headers.ContentType?.MediaType);
    }

    /// <summary>The partner client "partner-storefront", its token fetched through the gateway.</summary>
    private static async Task<HttpClient> GatewayPartnerClientAsync()
    {
        var client = new HttpClient { BaseAddress = GatewayUrl };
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

    private static Task<HttpResponseMessage> SendInternalStatusAsync(HttpClient client, Guid orderId, string internalKey)
    {
        var message = new HttpRequestMessage(HttpMethod.Put, $"/v1/internal/orders/{orderId}/status")
        {
            Content = JsonContent.Create(new { status = "Failed", reason = "E2E: the gateway must block this" }),
        };
        message.Headers.Add("X-Internal-Api-Key", internalKey);
        return client.SendAsync(message);
    }
}
