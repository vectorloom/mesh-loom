using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Inventory.Contracts;
using MassTransit.EntityFrameworkCoreIntegration;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orders.Api.Orders;
using Orders.Api.Pricing;
using Orders.Contracts;
using Orders.Infrastructure;

namespace Orders.Api.Tests;

/// <summary>
/// Milestone 6b part 2, end to end through POST /v1/orders: Orders.Api prices every order from
/// Inventory.Api (faked behind the real typed client and resilience pipeline). A tampered price is
/// a 409, an unknown product a 422, an unreachable Inventory.Api a 503, and none of them writes an
/// order or an outbox row; a correct order is placed at Inventory.Api's prices.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class OrderPricingTests(OrdersApiFixture fixture)
{
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;

    [Fact]
    public async Task ATamperedPrice_Is409_ListingEachChangedLine_AndWritesNothing()
    {
        var drill = fixture.Inventory.Add(25.00m);
        var bits = fixture.Inventory.Add(10.00m);
        var customer = NewCustomer();
        var client = await fixture.CreateAuthorizedClientAsync();

        var response = await client.PostAsJsonAsync("/v1/orders", Request(
            customer,
            new CreateOrderLineItemRequest(drill, 2, 1.00m),
            new CreateOrderLineItemRequest(bits, 1, 10.00m)));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OrderProblemTypes.PriceChanged, problem.GetProperty("type").GetString());
        var changes = problem.GetProperty(OrderProblemExtensions.PriceChanges).Deserialize<List<PriceChange>>(Web)!;
        Assert.Equal(new PriceChange(0, drill, 1.00m, 25.00m), Assert.Single(changes));

        await AssertNothingWrittenForAsync(customer);
    }

    /// <summary>
    /// An absent MassTransit outbox row after an HTTP call could just mean "already delivered"
    /// (FraudCheckTests explains). So this runs the command inside a transaction the test owns:
    /// anything the handler wrote would be visible here, uncommitted.
    /// </summary>
    [Fact]
    public async Task ATamperedPrice_AddsNoOrderOrOutboxRow_EvenUncommitted()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
        var mediator = scope.ServiceProvider.GetRequiredService<ISender>();
        var customer = NewCustomer();
        var line = fixture.Inventory.Line(40m) with { UnitPrice = 39.99m };
        // Milestone 7c: EF Core refuses a user-initiated transaction under the app's retrying
        // execution strategy unless it runs inside the strategy, which then retries the whole unit.
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync();

            await Assert.ThrowsAsync<PriceChangedException>(() => mediator.Send(new CreateOrderCommand(Request(customer, line), OrdersApiFixture.PartnerClientId)));

            Assert.Equal(0, await db.Orders.CountAsync(o => o.CustomerId == customer));
            Assert.Equal(0, await db.Set<OutboxMessage>().CountAsync(m => m.Body.Contains(customer)));
            Assert.Equal(0, await db.EventGridOutboxMessages.CountAsync(m => m.PayloadJson.Contains(customer)));
            Assert.DoesNotContain(db.ChangeTracker.Entries(), e => e.State != EntityState.Unchanged);
            await transaction.RollbackAsync();
        });
    }

    [Fact]
    public async Task AnUnknownProduct_Is422_NamingTheLine_AndWritesNothing()
    {
        var known = fixture.Inventory.Line(5m);
        var unknown = Guid.NewGuid();
        var customer = NewCustomer();
        var client = await fixture.CreateAuthorizedClientAsync();

        var response = await client.PostAsJsonAsync("/v1/orders", Request(customer, known, new CreateOrderLineItemRequest(unknown, 1, 5m)));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OrderProblemTypes.UnknownProduct, problem.GetProperty("type").GetString());
        Assert.Contains($"Line 1 names product {unknown}", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(new UnknownOrderLine(1, unknown), Assert.Single(problem.GetProperty(OrderProblemExtensions.UnknownLines).Deserialize<List<UnknownOrderLine>>(Web)!));
        await AssertNothingWrittenForAsync(customer);
    }

    public static TheoryData<string> Outages => ["503", "connection refused"];

    [Theory]
    [MemberData(nameof(Outages))]
    public async Task InventoryDown_Is503_AfterTheRetries_AndWritesNothing(string outage)
    {
        var line = fixture.Inventory.Line(8m);
        var customer = NewCustomer();
        var client = await fixture.CreateAuthorizedClientAsync();
        var attempts = 0;
        fixture.Inventory.Outage = () =>
        {
            Interlocked.Increment(ref attempts);
            return outage == "503"
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : throw new HttpRequestException("Connection refused (inventory.test:80)");
        };
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsJsonAsync("/v1/orders", Request(customer, line));
        }
        finally
        {
            fixture.Inventory.Outage = null;
        }

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(OrderProblemTypes.PricingUnavailable, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString());
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Equal(3, attempts); // the first try and the fixture's 2 retries: the pipeline ran first
        await AssertNothingWrittenForAsync(customer);
    }

    [Fact]
    public async Task ACorrectPrice_Is201_WithTheTotalComputedFromInventorysPrices()
    {
        var saw = fixture.Inventory.Add(19.99m);
        var tape = fixture.Inventory.Add(4.50m);
        var customer = NewCustomer();
        var client = await fixture.CreateAuthorizedClientAsync();

        // 19.990 and 4.5: the same values at another scale, which exact decimal equality accepts.
        var response = await client.PostAsJsonAsync("/v1/orders", Request(
            customer,
            new CreateOrderLineItemRequest(saw, 3, 19.990m),
            new CreateOrderLineItemRequest(tape, 2, 4.5m)));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var order = (await response.Content.ReadFromJsonAsync<OrderResponse>())!;
        Assert.Equal(68.97m, order.TotalAmount);
        Assert.Equal([19.99m, 4.50m], order.Items.Select(i => i.UnitPrice));
        var stored = await fixture.WithDbContextAsync(db => db.Orders.AsNoTracking().Include(o => o.Lines).SingleAsync(o => o.Id == order.OrderId));
        Assert.Equal(68.97m, stored.TotalAmount);
    }

    [Fact]
    public async Task OneBatchRead_PricesTheWholeOrder_EvenWithARepeatedProduct()
    {
        var product = fixture.Inventory.Add(3m);
        var client = await fixture.CreateAuthorizedClientAsync();
        var before = fixture.Inventory.BatchCalls;

        var response = await client.PostAsJsonAsync("/v1/orders", Request(
            NewCustomer(),
            new CreateOrderLineItemRequest(product, 1, 3m),
            new CreateOrderLineItemRequest(product, 2, 3m)));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(9m, (await response.Content.ReadFromJsonAsync<OrderResponse>())!.TotalAmount);
        Assert.Equal(before + 1, fixture.Inventory.BatchCalls);
    }

    [Fact]
    public async Task AFirstOrder_OverTheThreshold_AtInventorysPrices_IsStillHeldForReview()
    {
        var client = await fixture.CreateAuthorizedClientAsync();

        // 2 x 600 = 1200 at Inventory.Api's price, over FraudCheck:HighValueThreshold (1000).
        var response = await client.PostAsJsonAsync("/v1/orders", Request(NewCustomer(), fixture.Inventory.Line(600m, 2)));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var order = (await response.Content.ReadFromJsonAsync<OrderResponse>())!;
        Assert.Equal(1200m, order.TotalAmount);
        Assert.Equal("PendingReview", order.Status);
    }

    [Fact]
    public async Task MoreThanTheMaxLines_Is400_BeforeInventoryIsAsked()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var before = fixture.Inventory.BatchCalls;
        var lines = Enumerable.Range(0, CreateOrderCommandValidator.MaxLineItems + 1).Select(_ => fixture.Inventory.Line(1m)).ToArray();

        var response = await client.PostAsJsonAsync("/v1/orders", Request(NewCustomer(), lines));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, fixture.Inventory.BatchCalls);
    }

    private async Task AssertNothingWrittenForAsync(string customer)
    {
        Assert.Equal(0, await fixture.WithDbContextAsync(db => db.Orders.CountAsync(o => o.CustomerId == customer)));
        Assert.Equal(0, await fixture.WithDbContextAsync(db => db.EventGridOutboxMessages.CountAsync(m => m.PayloadJson.Contains(customer))));
        Assert.Equal(0, await fixture.WithDbContextAsync(db => db.Set<OutboxMessage>().CountAsync(m => m.Body.Contains(customer))));
    }

    private static string NewCustomer() => $"pricing-{Guid.NewGuid():N}";

    private static CreateOrderRequest Request(string customer, params CreateOrderLineItemRequest[] lines) =>
        new(customer, lines, TestOrderData.PaymentMethodToken, TestOrderData.Shipping);
}

/// <summary>The comparison rule and line handling of <see cref="OrderPricing"/>, without a host.</summary>
public class OrderPricingRuleTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    private static readonly IReadOnlyDictionary<Guid, ProductResponse> Catalog = new Dictionary<Guid, ProductResponse>
    {
        [A] = new(A, "A", "A", string.Empty, "T", "T", 10.00m, 1),
        [B] = new(B, "B", "B", string.Empty, "T", "T", 0.10m, 1),
    };

    [Theory]
    [InlineData("10")]
    [InlineData("10.0")]
    [InlineData("10.00")]
    [InlineData("10.000000")]
    public void TheSameValue_AtAnyScale_Matches(string submitted)
    {
        var prices = OrderPricing.CurrentPrices([new(A, 1, decimal.Parse(submitted, System.Globalization.CultureInfo.InvariantCulture))], Catalog);

        Assert.Equal(10.00m, Assert.Single(prices));
    }

    [Theory]
    [InlineData("9.999")]
    [InlineData("10.001")]
    [InlineData("10.0000001")]
    [InlineData("9.99")]
    public void AnyOtherValue_HoweverClose_IsAChangedPrice(string submitted)
    {
        var value = decimal.Parse(submitted, System.Globalization.CultureInfo.InvariantCulture);

        var changed = Assert.Throws<PriceChangedException>(() => OrderPricing.CurrentPrices([new(A, 1, value)], Catalog));

        Assert.Equal(new PriceChange(0, A, value, 10.00m), Assert.Single(changed.Changes));
    }

    [Fact]
    public void EveryChangedLine_IsListed_WithItsPosition()
    {
        var changed = Assert.Throws<PriceChangedException>(() =>
            OrderPricing.CurrentPrices([new(A, 1, 10m), new(B, 1, 0.01m), new(A, 2, 1m)], Catalog));

        Assert.Equal([new PriceChange(1, B, 0.01m, 0.10m), new PriceChange(2, A, 1m, 10.00m)], changed.Changes);
    }

    [Fact]
    public void AnUnknownProduct_TakesPrecedenceOverAChangedPrice()
    {
        var unknown = Guid.NewGuid();

        var thrown = Assert.Throws<UnknownProductsException>(() =>
            OrderPricing.CurrentPrices([new(A, 1, 1m), new(unknown, 1, 10m)], Catalog));

        Assert.Equal(new UnknownOrderLine(1, unknown), Assert.Single(thrown.Lines));
    }

    [Fact]
    public void OneOrderFitsInOneBatchRead()
    {
        Assert.True(CreateOrderCommandValidator.MaxLineItems <= ProductBatch.MaxIds);
    }

    [Fact]
    public void TheValidator_AllowsTheMaxLines_AndRefusesOneMore()
    {
        var validator = new CreateOrderCommandValidator();
        CreateOrderCommand With(int lines) => new(new CreateOrderRequest(
            "c",
            Enumerable.Range(0, lines).Select(_ => new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 1m)).ToList(),
            TestOrderData.PaymentMethodToken,
            TestOrderData.Shipping));

        Assert.True(validator.Validate(With(CreateOrderCommandValidator.MaxLineItems)).IsValid);
        Assert.False(validator.Validate(With(CreateOrderCommandValidator.MaxLineItems + 1)).IsValid);
    }
}
