using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Inventory.Contracts;
using Orders.Contracts;

namespace Orders.Api.Tests;

/// <summary>
/// Milestone 6b: Inventory.Api's batch product read (GET /v1/products/batch?ids=), in memory,
/// behind Orders.Api's real typed client and resilience pipeline (the fixture swaps only the
/// primary handler). Every test that places an order registers its products here first, with the
/// price it expects Orders.Api to use.
/// </summary>
public sealed class FakeInventoryApi : HttpMessageHandler
{
    private int _batchCalls;

    public ConcurrentDictionary<Guid, ProductResponse> Products { get; } = new();

    /// <summary>When set, every call fails this way (an outage), after Orders.Api's retries.</summary>
    public Func<HttpResponseMessage>? Outage { get; set; }

    public int BatchCalls => _batchCalls;

    /// <summary>A new product at <paramref name="price"/>; returns its id.</summary>
    public Guid Add(decimal price)
    {
        var id = Guid.NewGuid();
        Products[id] = new ProductResponse(id, $"SKU-{id:N}"[..12], $"Product {id:N}"[..16], string.Empty, "Test", "Test", price, 100);
        return id;
    }

    public void SetPrice(Guid productId, decimal price) => Products[productId] = Products[productId] with { Price = price };

    /// <summary>An order line for a new product at <paramref name="price"/>, sent at that price.</summary>
    public CreateOrderLineItemRequest Line(decimal price, int quantity = 1) => new(Add(price), quantity, price);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Outage is { } outage)
        {
            return Task.FromResult(outage());
        }

        var uri = request.RequestUri!;
        if (uri.AbsolutePath == "/" + ProductBatch.Route)
        {
            Interlocked.Increment(ref _batchCalls);
            var ids = (System.Web.HttpUtility.ParseQueryString(uri.Query)["ids"] ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(Guid.Parse)
                .ToHashSet();
            var found = ids.Where(Products.ContainsKey).Select(id => Products[id]).ToList();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(found) });
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    protected override void Dispose(bool disposing)
    {
        // The handler factory disposes handlers when their lifetime ends; the fake outlives that.
    }
}
