using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Orders.Api.Auth;
using Orders.Contracts;
using Orders.Domain;

namespace Orders.Api.Tests;

/// <summary>
/// Milestone 6b part 1: a partner client sees only the orders it created. Another client's order,
/// and an order placed before 6b (no client recorded), is the same 404 as one that doesn't exist,
/// on the read and in the by-customer list. The internal endpoints are unchanged.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class OrderOwnershipTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task AnOrder_IsVisibleToTheClientThatCreatedIt_AndA404ToAnyOther()
    {
        var clientA = await fixture.CreateAuthorizedClientAsync();
        var clientB = await fixture.CreateAuthorizedClientAsync(OrdersApiFixture.OtherPartnerClientId, OrdersApiFixture.OtherPartnerClientSecret);
        var customer = $"owner-{Guid.NewGuid():N}";
        var created = await CreateAsync(clientA, customer);

        var readByA = await clientA.GetAsync($"/v1/orders/{created.OrderId}");
        var readByB = await clientB.GetAsync($"/v1/orders/{created.OrderId}");
        var missing = await clientB.GetAsync($"/v1/orders/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.OK, readByA.StatusCode);
        Assert.Equal(created.OrderId, (await readByA.Content.ReadFromJsonAsync<OrderResponse>())!.OrderId);
        Assert.Equal(HttpStatusCode.NotFound, readByB.StatusCode);
        // Not a 403, and indistinguishable from an order that doesn't exist.
        Assert.Equal(missing.StatusCode, readByB.StatusCode);
        Assert.Equal(
            (await missing.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("title").GetString(),
            (await readByB.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task TheCustomerList_HoldsOnlyTheCallingClientsOrders()
    {
        var clientA = await fixture.CreateAuthorizedClientAsync();
        var clientB = await fixture.CreateAuthorizedClientAsync(OrdersApiFixture.OtherPartnerClientId, OrdersApiFixture.OtherPartnerClientSecret);
        var customer = $"shared-customer-{Guid.NewGuid():N}";
        var byA = await CreateAsync(clientA, customer);
        var byB = await CreateAsync(clientB, customer);

        var listA = await clientA.GetFromJsonAsync<OrderListResponse>($"/v1/orders?customerId={customer}");
        var listB = await clientB.GetFromJsonAsync<OrderListResponse>($"/v1/orders?customerId={customer}");

        Assert.Equal(1, listA!.TotalCount);
        Assert.Equal(byA.OrderId, Assert.Single(listA.Items).OrderId);
        Assert.Equal(1, listB!.TotalCount);
        Assert.Equal(byB.OrderId, Assert.Single(listB.Items).OrderId);
    }

    [Fact]
    public async Task AnOrderFromBefore6b_WithNoClient_IsA404ToEveryPartner_AndInNoList()
    {
        var customer = $"legacy-{Guid.NewGuid():N}";
        var orderId = Guid.NewGuid();
        await fixture.WithDbContextAsync(async db =>
        {
            db.Orders.Add(new Order { Id = orderId, CustomerId = customer, Status = OrderStatus.Pending, CreatedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });

        foreach (var (clientId, secret) in new[]
                 {
                     (OrdersApiFixture.PartnerClientId, OrdersApiFixture.PartnerClientSecret),
                     (OrdersApiFixture.StorefrontClientId, OrdersApiFixture.StorefrontClientSecret),
                     (OrdersApiFixture.OtherPartnerClientId, OrdersApiFixture.OtherPartnerClientSecret),
                 })
        {
            var client = await fixture.CreateAuthorizedClientAsync(clientId, secret);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/v1/orders/{orderId}")).StatusCode);
            Assert.Equal(0, (await client.GetFromJsonAsync<OrderListResponse>($"/v1/orders?customerId={customer}"))!.TotalCount);
        }

        // The internal endpoints are unchanged: the saga can still move it.
        var update = await fixture.CreateInternalClient().PutAsJsonAsync(
            $"/v1/internal/orders/{orderId}/status", new UpdateOrderStatusRequest("Failed", "Legacy order, test."));
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
    }

    [Fact]
    public async Task CreatingAnOrder_RecordsTheClient_ButTheResponseDoesNotCarryIt()
    {
        var client = await fixture.CreateAuthorizedClientAsync(OrdersApiFixture.OtherPartnerClientId, OrdersApiFixture.OtherPartnerClientSecret);

        var response = await client.PostAsJsonAsync("/v1/orders", Request($"record-{Guid.NewGuid():N}"));
        var body = await response.Content.ReadAsStringAsync();
        var orderId = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("orderId").GetGuid();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.DoesNotContain("clientId", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(OrdersApiFixture.OtherPartnerClientId, body, StringComparison.Ordinal);
        Assert.Equal(
            OrdersApiFixture.OtherPartnerClientId,
            await fixture.WithDbContextAsync(db => db.Orders.Where(o => o.Id == orderId).Select(o => o.CreatedByClientId).SingleAsync()));
    }

    /// <summary>A validly signed token that says nothing about its client (PartnerTokenService
    /// never issues one) is refused, rather than treated as a client of its own.</summary>
    [Fact]
    public async Task ATokenWithoutAClientId_IsForbidden()
    {
        var options = fixture.Services.GetRequiredService<IOptions<PartnerAuthOptions>>().Value;
        var jwt = new JwtSecurityToken(
            issuer: options.Issuer,
            audience: options.Audience,
            claims: [new Claim(PartnerClaims.Scope, PartnerClaims.OrdersScope)],
            notBefore: DateTime.UtcNow,
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(OrdersApiFixture.SigningKey)), SecurityAlgorithms.HmacSha256));
        var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));

        var response = await client.GetAsync($"/v1/orders?customerId=anyone");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static async Task<OrderResponse> CreateAsync(HttpClient client, string customer)
    {
        var response = await client.PostAsJsonAsync("/v1/orders", Request(customer));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OrderResponse>())!;
    }

    private static CreateOrderRequest Request(string customer) => new(
        customer,
        [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 12m)],
        TestOrderData.PaymentMethodToken,
        TestOrderData.Shipping);
}
