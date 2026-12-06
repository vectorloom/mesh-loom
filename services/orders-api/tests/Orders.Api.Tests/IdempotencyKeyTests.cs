using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.EntityFrameworkCore;
using Orders.Api.Idempotency;
using Orders.Api.Orders;
using Orders.Contracts;
using Orders.Domain;
using Orders.Infrastructure.Idempotency;

namespace Orders.Api.Tests;

/// <summary>
/// Milestone 6b part 3: the optional Idempotency-Key header on POST /v1/orders. The same client,
/// key and body place one order and get the first response replayed; a different body under the
/// key is a 422; keys are per client; racing duplicates resolve to one winner; a refused order
/// isn't stored; keys expire.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class IdempotencyKeyTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task TheSameKeyAndBody_ReplaysTheFirstResponse_AndPlacesOneOrder()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var request = NewRequest();
        var key = NewKey();

        var first = await PostAsync(client, request, key);
        var firstBody = await first.Content.ReadAsStringAsync();
        // A replay is answered from the stored response, so it needs neither the same prices nor
        // Inventory.Api at all.
        fixture.Inventory.Outage = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        HttpResponseMessage second;
        try
        {
            second = await PostAsync(client, request, key);
        }
        finally
        {
            fixture.Inventory.Outage = null;
        }

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.False(first.Headers.Contains(IdempotencyOptions.ReplayedHeaderName));
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal("true", Assert.Single(second.Headers.GetValues(IdempotencyOptions.ReplayedHeaderName)));
        Assert.Equal(firstBody, await second.Content.ReadAsStringAsync());
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.Equal("application/json", second.Content.Headers.ContentType?.MediaType);

        var orderId = JsonDocument.Parse(firstBody).RootElement.GetProperty("orderId").GetGuid();
        Assert.Equal($"/v1/orders/{orderId}", first.Headers.Location?.ToString());
        Assert.Equal(1, await OrderCountAsync(request.CustomerId));
        Assert.Equal(1, await EventGridRowCountAsync(orderId));
    }

    /// <summary>The fingerprint is of the bound request, not the raw bytes: reordered properties,
    /// other whitespace and another scale for a price are the same request.</summary>
    [Fact]
    public async Task TheSameRequest_WrittenDifferently_IsStillAReplay()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var line = fixture.Inventory.Line(12.5m, 2);
        var customer = NewCustomer();
        var key = NewKey();
        var compact = $$$"""{"customerId":"{{{customer}}}","items":[{"productId":"{{{line.ProductId}}}","quantity":2,"unitPrice":12.5}],"paymentMethodToken":"{{{TestOrderData.PaymentMethodToken}}}","shipping":{"recipientName":"{{{TestOrderData.Shipping.RecipientName}}}","address":"{{{TestOrderData.Shipping.Address}}}"}}""";
        var reordered = $$"""
            {
              "shipping": { "address": "{{TestOrderData.Shipping.Address}}", "recipientName": "{{TestOrderData.Shipping.RecipientName}}" },
              "paymentMethodToken": "{{TestOrderData.PaymentMethodToken}}",
              "items": [ { "unitPrice": 12.50, "quantity": 2, "productId": "{{line.ProductId.ToString().ToUpperInvariant()}}" } ],
              "customerId": "{{customer}}"
            }
            """;

        var first = await PostRawAsync(client, compact, key);
        var second = await PostRawAsync(client, reordered, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.True(second.Headers.Contains(IdempotencyOptions.ReplayedHeaderName));
        Assert.Equal(1, await OrderCountAsync(customer));
    }

    [Fact]
    public async Task TheSameKey_WithADifferentBody_Is422_AndWritesNothing()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var request = NewRequest();
        var key = NewKey();
        await PostAsync(client, request, key);

        var changed = request with { Items = [request.Items[0] with { Quantity = request.Items[0].Quantity + 1 }] };
        var response = await PostAsync(client, changed, key);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(OrderProblemTypes.IdempotencyKeyReused, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString());
        Assert.Equal(1, await OrderCountAsync(request.CustomerId));
        Assert.Equal(1, await fixture.WithDbContextAsync(db => db.IdempotencyKeys.CountAsync(k => k.Key == key)));
    }

    [Fact]
    public async Task TheSameKey_FromAnotherClient_IsIndependent()
    {
        var clientA = await fixture.CreateAuthorizedClientAsync();
        var clientB = await fixture.CreateAuthorizedClientAsync(OrdersApiFixture.OtherPartnerClientId, OrdersApiFixture.OtherPartnerClientSecret);
        var request = NewRequest();
        var key = NewKey();

        var byA = await PostAsync(clientA, request, key);
        var byB = await PostAsync(clientB, request, key);

        Assert.Equal(HttpStatusCode.Created, byB.StatusCode);
        Assert.False(byB.Headers.Contains(IdempotencyOptions.ReplayedHeaderName));
        Assert.NotEqual(
            (await byA.Content.ReadFromJsonAsync<OrderResponse>())!.OrderId,
            (await byB.Content.ReadFromJsonAsync<OrderResponse>())!.OrderId);
        Assert.Equal(2, await OrderCountAsync(request.CustomerId));
    }

    [Fact]
    public async Task KeysAreCaseSensitive()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var request = NewRequest();
        var key = "Checkout-" + Guid.NewGuid().ToString("N");

        await PostAsync(client, request, key);
        var other = await PostAsync(client, request, key.ToUpperInvariant());

        Assert.False(other.Headers.Contains(IdempotencyOptions.ReplayedHeaderName));
        Assert.Equal(2, await OrderCountAsync(request.CustomerId));
    }

    /// <summary>
    /// Duplicates in parallel: the (ClientId, Key) primary key lets exactly one commit; every
    /// other request either finds its record or loses the insert, catches the violation, re-reads
    /// and replays. One order, one Event Grid outbox row, one OrderPlaced through the MassTransit
    /// outbox (its rows are deleted once delivered, so the queue is where to count them).
    /// </summary>
    [Fact]
    public async Task ConcurrentDuplicates_PlaceExactlyOneOrder_AndTheRestReplayIt()
    {
        const int parallel = 8;
        var clients = await Task.WhenAll(Enumerable.Range(0, parallel).Select(_ => fixture.CreateAuthorizedClientAsync()));
        var request = NewRequest();
        var key = NewKey();
        using var start = new ManualResetEventSlim();

        var sends = clients.Select(client => Task.Run(async () =>
        {
            start.Wait();
            return await PostAsync(client, request, key);
        })).ToList();
        start.Set();
        var responses = await Task.WhenAll(sends);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadAsStringAsync()));
        Assert.Single(bodies.Distinct());
        Assert.Equal(parallel - 1, responses.Count(r => r.Headers.Contains(IdempotencyOptions.ReplayedHeaderName)));

        var orderId = JsonDocument.Parse(bodies[0]).RootElement.GetProperty("orderId").GetGuid();
        Assert.Equal(1, await OrderCountAsync(request.CustomerId));
        Assert.Equal(1, await EventGridRowCountAsync(orderId));
        Assert.Equal(1, await fixture.WithDbContextAsync(db => db.IdempotencyKeys.CountAsync(k => k.Key == key)));
        Assert.Equal(1, await CountOrderPlacedOnTriggerQueueAsync(request.CustomerId));
    }

    /// <summary>
    /// The losing side of the race, made deterministic: the competing request's record (and its
    /// order) is committed after this request looked the key up and before it inserts its own (in
    /// the Inventory.Api call between the two). The insert then violates the primary key, the
    /// whole transaction rolls back, and the request replays the winner.
    /// </summary>
    [Fact]
    public async Task ALosingInsert_CatchesTheViolation_RollsBack_AndReplaysTheWinner()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var request = NewRequest();
        var key = NewKey();
        var winner = new OrderResponse(Guid.NewGuid(), request.CustomerId, "Pending", 1m, DateTimeOffset.UtcNow, [], TestOrderData.Shipping);
        var winnerBody = JsonSerializer.Serialize(winner, JsonSerializerOptions.Web);
        fixture.Inventory.BeforeBatchAnswer = () => fixture.WithDbContextAsync(async db =>
        {
            db.Orders.Add(new Order { Id = winner.OrderId, CustomerId = request.CustomerId, Status = OrderStatus.Pending, CreatedAt = winner.CreatedAt, CreatedByClientId = OrdersApiFixture.PartnerClientId });
            db.IdempotencyKeys.Add(new IdempotencyRecord
            {
                ClientId = OrdersApiFixture.PartnerClientId,
                Key = key,
                RequestHash = RequestFingerprint.Of(request),
                OrderId = winner.OrderId,
                ResponseStatusCode = 201,
                ResponseBody = winnerBody,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
            });
            return await db.SaveChangesAsync();
        });
        var duplicateKeyFailuresBefore = DuplicateKeyFailures();
        HttpResponseMessage response;
        try
        {
            response = await PostAsync(client, request, key);
        }
        finally
        {
            fixture.Inventory.BeforeBatchAnswer = null;
        }

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.Contains(IdempotencyOptions.ReplayedHeaderName));
        Assert.Equal(winnerBody, await response.Content.ReadAsStringAsync());
        // Milestone 7c: the losing insert ran once. 2627 isn't retryable under the deadlock-only
        // execution strategy (ADR 0031), so the violation reached the handler's catch at once.
        Assert.Equal(1, DuplicateKeyFailures() - duplicateKeyFailuresBefore);
        Assert.Equal($"/v1/orders/{winner.OrderId}", response.Headers.Location?.ToString());
        // Only the winner's order: the loser's order and both its outbox rows were rolled back.
        Assert.Equal(winner.OrderId, Assert.Single(await fixture.WithDbContextAsync(db => db.Orders.Where(o => o.CustomerId == request.CustomerId).Select(o => o.Id).ToListAsync())));
        Assert.Equal(0, await fixture.WithDbContextAsync(db => db.EventGridOutboxMessages.CountAsync(m => m.PayloadJson.Contains(request.CustomerId))));
    }

    /// <summary>A refusal isn't stored under the key (see CreateOrderCommandHandler): after the
    /// cart is fixed, the same key places the order.</summary>
    [Fact]
    public async Task ARefused409Or422_IsNotStored_SoTheSameKeyPlacesTheOrderOnceFixed()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var key = NewKey();
        var line = fixture.Inventory.Line(30m);
        var customer = NewCustomer();
        CreateOrderRequest With(params CreateOrderLineItemRequest[] lines) => new(customer, lines, TestOrderData.PaymentMethodToken, TestOrderData.Shipping);

        var stalePrice = await PostAsync(client, With(line with { UnitPrice = 29m }), key);
        var unknownProduct = await PostAsync(client, With(new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 30m)), key);
        var fixedCart = await PostAsync(client, With(line), key);

        Assert.Equal(HttpStatusCode.Conflict, stalePrice.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownProduct.StatusCode);
        Assert.Equal(HttpStatusCode.Created, fixedCart.StatusCode);
        Assert.False(fixedCart.Headers.Contains(IdempotencyOptions.ReplayedHeaderName));
        Assert.Equal(1, await OrderCountAsync(customer));
    }

    [Fact]
    public async Task AnExpiredKey_IsForgotten_AndTheSweepDeletesOnlyExpiredKeys()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var key = NewKey();
        var live = NewKey();
        var request = NewRequest();
        await PostAsync(client, request, key);
        await PostAsync(client, NewRequest(), live);
        await fixture.WithDbContextAsync(db => db.IdempotencyKeys.Where(k => k.Key == key)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.ExpiresAtUtc, DateTimeOffset.UtcNow.AddMinutes(-1))));

        // A different body under the expired key would have been a 422; now it is a new order.
        var reused = await PostAsync(client, NewRequest() with { CustomerId = request.CustomerId }, key);

        Assert.Equal(HttpStatusCode.Created, reused.StatusCode);
        Assert.False(reused.Headers.Contains(IdempotencyOptions.ReplayedHeaderName));
        Assert.Equal(2, await OrderCountAsync(request.CustomerId));

        await fixture.WithDbContextAsync(db => db.IdempotencyKeys.Where(k => k.Key == key)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.ExpiresAtUtc, DateTimeOffset.UtcNow.AddMinutes(-1))));
        await fixture.WithDbContextAsync(db => IdempotencyKeyCleanupService.DeleteExpiredAsync(db, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(0, await fixture.WithDbContextAsync(db => db.IdempotencyKeys.CountAsync(k => k.Key == key)));
        Assert.Equal(1, await fixture.WithDbContextAsync(db => db.IdempotencyKeys.CountAsync(k => k.Key == live)));
    }

    [Fact]
    public async Task WithoutAKey_NothingIsStored_AndEachPostPlacesAnOrder()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var request = NewRequest();

        var first = await client.PostAsJsonAsync("/v1/orders", request);
        var second = await client.PostAsJsonAsync("/v1/orders", request);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(2, await OrderCountAsync(request.CustomerId));
        var ids = new[] { first, second }.Select(r => r.Headers.Location!.ToString().Split('/')[^1]).ToList();
        Assert.Equal(0, await fixture.WithDbContextAsync(db => db.IdempotencyKeys.CountAsync(k => ids.Contains(k.OrderId.ToString()))));
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    [InlineData("café")]
    [InlineData("slash/key")]
    public async Task AMalformedKey_Is400_AndPlacesNothing(string key)
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var request = NewRequest();

        var response = await PostAsync(client, request, key);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(IdempotencyOptions.HeaderName, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, await OrderCountAsync(request.CustomerId));
    }

    [Fact]
    public async Task AKeyOf64Characters_IsAccepted_And65_Is400()
    {
        var client = await fixture.CreateAuthorizedClientAsync();

        var at = await PostAsync(client, NewRequest(), new string('k', 56) + Guid.NewGuid().ToString("N")[..8]);
        var over = await PostAsync(client, NewRequest(), new string('k', 65));

        Assert.Equal(HttpStatusCode.Created, at.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, over.StatusCode);
    }

    [Fact]
    public async Task Swagger_DocumentsTheHeader_OnCreateOrder()
    {
        using var document = JsonDocument.Parse(await fixture.CreateClient().GetStringAsync("/swagger/v1/swagger.json"));
        var operation = document.RootElement.GetProperty("paths").GetProperty("/v1/orders").GetProperty("post");

        var header = Assert.Single(operation.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == IdempotencyOptions.HeaderName);
        Assert.Equal("header", header.GetProperty("in").GetString());
        Assert.False(header.TryGetProperty("required", out var required) && required.GetBoolean());
        Assert.Contains("24 hours", header.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Equal(64, header.GetProperty("schema").GetProperty("maxLength").GetInt32());
        Assert.True(operation.GetProperty("responses").GetProperty("201").GetProperty("headers").TryGetProperty(IdempotencyOptions.ReplayedHeaderName, out _));

        // Only on that operation.
        var get = document.RootElement.GetProperty("paths").GetProperty("/v1/orders").GetProperty("get");
        Assert.DoesNotContain(
            get.TryGetProperty("parameters", out var getParameters) ? getParameters.EnumerateArray().ToList() : [],
            p => p.GetProperty("name").GetString() == IdempotencyOptions.HeaderName);
    }

    private CreateOrderRequest NewRequest() =>
        new(NewCustomer(), [fixture.Inventory.Line(15m, 2)], TestOrderData.PaymentMethodToken, TestOrderData.Shipping);

    private static string NewCustomer() => $"idem-{Guid.NewGuid():N}";

    private static string NewKey() => Guid.NewGuid().ToString();

    /// <summary>App INSERT batches that failed with a duplicate key on IdempotencyKeys, so far.</summary>
    private int DuplicateKeyFailures() => fixture.SqlCommands.Failures.Count(f =>
        f.Number is 2627 or 2601 && f.CommandText.Contains("INSERT INTO [IdempotencyKeys]", StringComparison.Ordinal));

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, CreateOrderRequest request, string key)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/orders") { Content = JsonContent.Create(request) };
        message.Headers.TryAddWithoutValidation(IdempotencyOptions.HeaderName, key);
        return await client.SendAsync(message);
    }

    private static async Task<HttpResponseMessage> PostRawAsync(HttpClient client, string json, string key)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/orders") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        message.Headers.TryAddWithoutValidation(IdempotencyOptions.HeaderName, key);
        return await client.SendAsync(message);
    }

    private Task<int> OrderCountAsync(string customer) =>
        fixture.WithDbContextAsync(db => db.Orders.CountAsync(o => o.CustomerId == customer));

    private Task<int> EventGridRowCountAsync(Guid orderId)
    {
        var id = orderId.ToString();
        return fixture.WithDbContextAsync(db => db.EventGridOutboxMessages.CountAsync(m => m.PayloadJson.Contains(id)));
    }

    /// <summary>OrderPlaced messages for <paramref name="customer"/> that reach order-placed-trigger:
    /// waits for the first, then keeps receiving for a further 10 s to catch any duplicate. Other
    /// tests' messages on the shared queue are completed along the way, as the fixture's helper does.</summary>
    private async Task<int> CountOrderPlacedOnTriggerQueueAsync(string customer)
    {
        await using var serviceBus = new ServiceBusClient(fixture.ServiceBusConnectionString);
        await using var receiver = serviceBus.CreateReceiver("order-placed-trigger");
        var count = 0;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(2));
            if (message is null)
            {
                continue;
            }

            await receiver.CompleteMessageAsync(message);
            if (message.Body.ToString().Contains(customer, StringComparison.Ordinal) && count++ == 0)
            {
                deadline = DateTime.UtcNow.AddSeconds(10);
            }
        }

        return count;
    }
}

/// <summary><see cref="RequestFingerprint"/> and the key rule, without a host.</summary>
public class RequestFingerprintTests
{
    private static readonly CreateOrderRequest Request = new(
        "customer-1",
        [new CreateOrderLineItemRequest(Guid.Parse("6f1c5a54-1f1e-4d7a-9a52-1d5a0c1e2b3f"), 2, 10.00m)],
        "pm_test_visa",
        new ShippingDetails("Ada", "1 Way"));

    [Fact]
    public void TheSameValues_HashAlike_WhateverThePricesScale()
    {
        Assert.Equal(RequestFingerprint.Of(Request), RequestFingerprint.Of(Request with { Items = [Request.Items[0] with { UnitPrice = 10m }] }));
    }

    public static TheoryData<CreateOrderRequest> Changed => new()
    {
        Request with { CustomerId = "customer-2" },
        Request with { Items = [Request.Items[0] with { Quantity = 3 }] },
        Request with { Items = [Request.Items[0] with { UnitPrice = 10.01m }] },
        Request with { Items = [Request.Items[0] with { ProductId = Guid.NewGuid() }] },
        Request with { Items = [Request.Items[0], Request.Items[0]] },
        Request with { PaymentMethodToken = "pm_test_amex" },
        Request with { Shipping = new ShippingDetails("Ada", "2 Way") },
        Request with { Shipping = new ShippingDetails("ada", "1 Way") },
    };

    [Theory]
    [MemberData(nameof(Changed))]
    public void AnyChangedValue_ChangesTheHash(CreateOrderRequest changed)
    {
        Assert.NotEqual(RequestFingerprint.Of(Request), RequestFingerprint.Of(changed));
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("6f1c5a54-1f1e-4d7a-9a52-1d5a0c1e2b3f", true)]
    [InlineData("checkout:01HZX3.attempt_2", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("tab\there", false)]
    public void TheKeyRule(string key, bool valid)
    {
        Assert.Equal(valid, IdempotencyOptions.IsValidKey(key));
    }

    [Fact]
    public void TheValidator_RefusesAMalformedHeader_AndAllowsNone()
    {
        var validator = new CreateOrderCommandValidator();

        Assert.True(validator.Validate(new CreateOrderCommand(Request, "client", null)).IsValid);
        Assert.True(validator.Validate(new CreateOrderCommand(Request, "client", "ok-key")).IsValid);
        var invalid = validator.Validate(new CreateOrderCommand(Request, "client", new string('x', 65)));
        Assert.Equal(IdempotencyOptions.HeaderName, Assert.Single(invalid.Errors).PropertyName);
    }
}
