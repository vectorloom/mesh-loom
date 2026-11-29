using System.Net;
using BuildingBlocks.ServiceAuth;
using Microsoft.AspNetCore.Hosting;
using Storefront.Web.Api;
using Storefront.Web.Tests.Support;

namespace Storefront.Web.Tests;

/// <summary>
/// The Storefront is an Experience-layer app and never holds the internal API key (section 15):
/// its clients are built with SendInternalApiKey = false. This drives every downstream call it
/// makes (products, categories, cart, token, checkout, order reads, health) in a host that DOES
/// have InternalAuth:ApiKey configured, so a client that stamped the header would leak it, and
/// asserts no request to Orders.Api or Inventory.Api carried it.
/// </summary>
public sealed class InternalKeyNeverSentTests(StorefrontFactory factory) : IClassFixture<StorefrontFactory>
{
    [Fact]
    public async Task NoRequestToOrdersApiOrInventoryApi_CarriesTheInternalKey()
    {
        using var keyed = factory.WithWebHostBuilder(builder => builder.UseSetting("InternalAuth:ApiKey", "must-never-leave-the-storefront"));
        var drill = factory.Inventory.Add("Key Guard Drill", 30m);
        using var browser = new StoreBrowser(keyed.CreateClient(new() { HandleCookies = true, AllowAutoRedirect = false }));

        await browser.RegisterAsync();
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/api/products")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/api/products/categories")).StatusCode);
        await browser.SendAsync(HttpMethod.Post, "/api/cart/items", new AddCartItemRequest(drill.Id, 1));
        await browser.OpenCheckoutAsync();
        var checkout = await browser.SendAsync(HttpMethod.Post, "/api/checkout", new CheckoutRequest("pm_test_visa", new ShippingForm("Key Guard", "1 Header Lane")));
        Assert.Equal(HttpStatusCode.Created, checkout.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync(checkout.Headers.Location)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/api/orders")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/health/ready")).StatusCode);

        var seen = factory.Inventory.Requests.Concat(factory.Orders.Requests).ToList();
        Assert.Contains(seen, r => r.PathAndQuery.StartsWith("/v1/products", StringComparison.Ordinal));
        Assert.Contains(seen, r => r.PathAndQuery == "/connect/token");
        Assert.Contains(seen, r => r.PathAndQuery == "/v1/orders" && r.Method == HttpMethod.Post);
        Assert.All(seen, request =>
        {
            Assert.NotNull(request.HeaderNames);
            Assert.DoesNotContain(InternalServiceAuthDefaults.HeaderName, request.HeaderNames, StringComparer.OrdinalIgnoreCase);
        });
    }
}
