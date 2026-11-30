using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Inventory.Contracts;
using Orders.Contracts;

namespace Storefront.Web.Tests.Support;

/// <summary>A request a fake API received, captured eagerly (the request is disposed).</summary>
/// <param name="HeaderNames">Every request header's name (Milestone 6: the internal-key guard).</param>
/// <param name="IdempotencyKey">The Idempotency-Key header's value, if any (Milestone 6b).</param>
public sealed record SeenRequest(HttpMethod Method, string PathAndQuery, string? Authorization, string Body, IReadOnlyCollection<string>? HeaderNames = null, string? IdempotencyKey = null);

/// <summary>Shared by both fakes: records requests and lets a test override any answer.</summary>
public abstract class FakeApi : HttpMessageHandler
{
    private readonly ConcurrentQueue<SeenRequest> _requests = new();

    public IReadOnlyList<SeenRequest> Requests => _requests.ToList();

    /// <summary>Answer instead of the fake's own logic when it returns non-null.</summary>
    public Func<SeenRequest, HttpResponseMessage?>? Override { get; set; }

    /// <summary>Delays every answer (for timeout tests).</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Delays the answer to particular requests, instead of <see cref="Delay"/> when it
    /// returns more than zero (Milestone 6b: one attempt timing out, then its retry).</summary>
    public Func<SeenRequest, TimeSpan>? DelayFor { get; set; }

    public static HttpResponseMessage Json<T>(HttpStatusCode status, T body) => new(status) { Content = JsonContent.Create(body) };

    public static HttpResponseMessage Problem(HttpStatusCode status, string title, string detail, IDictionary<string, string[]>? errors = null)
    {
        var body = new Dictionary<string, object?> { ["title"] = title, ["status"] = (int)status, ["detail"] = detail };
        if (errors is not null)
        {
            body["errors"] = errors;
        }

        var response = Json(status, body);
        response.Content.Headers.ContentType = new("application/problem+json");
        return response;
    }

    protected sealed override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var seen = new SeenRequest(
            request.Method,
            request.RequestUri!.PathAndQuery,
            request.Headers.Authorization?.ToString(),
            request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken),
            request.Headers.Select(h => h.Key).ToList(),
            request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null);
        _requests.Enqueue(seen);

        var delay = DelayFor?.Invoke(seen) is { } specific && specific > TimeSpan.Zero ? specific : Delay;
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken);
        }

        if (request.RequestUri.AbsolutePath is "/health" or "/health/ready")
        {
            return Override?.Invoke(seen) ?? new HttpResponseMessage(HttpStatusCode.OK);
        }

        return Override?.Invoke(seen) ?? Answer(seen);
    }

    protected abstract HttpResponseMessage Answer(SeenRequest request);

    protected override void Dispose(bool disposing)
    {
        // The handler factory disposes handlers when their lifetime ends; the fake outlives that.
    }
}

/// <summary>Inventory.Api's product reads over an in-memory catalogue.</summary>
public sealed class FakeInventoryApi : FakeApi
{
    public ConcurrentDictionary<Guid, ProductResponse> Products { get; } = new();

    public ProductResponse Add(string name, decimal price, int stock = 50, string category = "Hand Tools")
    {
        var product = new ProductResponse(Guid.NewGuid(), $"SKU-{name}", name, $"{name} description", category, "Test", price, stock);
        Products[product.Id] = product;
        return product;
    }

    public void SetPrice(Guid productId, decimal price) => Products[productId] = Products[productId] with { Price = price };

    protected override HttpResponseMessage Answer(SeenRequest request)
    {
        var uri = new Uri("http://inventory.test" + request.PathAndQuery);
        var path = uri.AbsolutePath;
        if (path == "/v1/products/categories")
        {
            return Json(HttpStatusCode.OK, Products.Values.Select(p => p.Category).Distinct().Order().ToList());
        }

        if (path == "/v1/products")
        {
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var category = query["category"];
            var skip = int.Parse(query["skip"] ?? "0");
            var take = int.Parse(query["take"] ?? "20");
            var matching = Products.Values
                .Where(p => category is null || string.Equals(p.Category, category, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Name)
                .ToList();
            return Json(HttpStatusCode.OK, new PagedResponse<ProductResponse>(matching.Skip(skip).Take(take).ToList(), skip, take, matching.Count));
        }

        if (path.StartsWith("/v1/products/", StringComparison.Ordinal) && Guid.TryParse(path["/v1/products/".Length..], out var id))
        {
            return Products.TryGetValue(id, out var product)
                ? Json(HttpStatusCode.OK, product)
                : Problem(HttpStatusCode.NotFound, "Product not found.", "No product " + id);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}

/// <summary>Orders.Api: the token endpoint and the partner order endpoints, in memory.</summary>
public sealed class FakeOrdersApi : FakeApi
{
    public const string ClientSecret = "storefront-test-secret";

    private int _tokensIssued;

    public ConcurrentDictionary<Guid, OrderResponse> Orders { get; } = new();

    /// <summary>The bodies POST /v1/orders received and placed, deserialized (a replayed
    /// Idempotency-Key isn't placed again).</summary>
    public List<CreateOrderRequest> Placed { get; } = [];

    /// <summary>Milestone 6b: the order each Idempotency-Key placed, replayed for a repeat, as
    /// Orders.Api does.</summary>
    public ConcurrentDictionary<string, OrderResponse> ByIdempotencyKey { get; } = new();

    /// <summary>Milestone 6b: when set, POST /v1/orders checks every line against these products,
    /// as Orders.Api checks against Inventory.Api: a different price is a 409 price-changed, an
    /// unknown product a 422. Refusals aren't stored under the key.</summary>
    public FakeInventoryApi? PriceSource { get; set; }

    public int TokensIssued => _tokensIssued;

    public int TokenLifetimeSeconds { get; set; } = 1800;

    /// <summary>Tokens the fake no longer accepts (as after a signing-key change).</summary>
    public ConcurrentDictionary<string, bool> RevokedTokens { get; } = new();

    public IEnumerable<SeenRequest> OrderCalls => Requests.Where(r => r.PathAndQuery.StartsWith("/v1/orders", StringComparison.Ordinal));

    public OrderResponse AddOrder(string customerId, string status = "Pending", string? trackingNumber = null, string? statusReason = null)
    {
        var order = new OrderResponse(Guid.NewGuid(), customerId, status, 21m, DateTimeOffset.UtcNow, [new OrderLineItemResponse(Guid.NewGuid(), 3, 7m)], new ShippingDetails("A", "B"), trackingNumber, statusReason);
        Orders[order.OrderId] = order;
        return order;
    }

    protected override HttpResponseMessage Answer(SeenRequest request)
    {
        var uri = new Uri("http://orders.test" + request.PathAndQuery);
        var path = uri.AbsolutePath;

        if (path == "/connect/token")
        {
            var form = System.Web.HttpUtility.ParseQueryString(request.Body);
            if (form["client_id"] != "storefront-web" || form["client_secret"] != ClientSecret || form["grant_type"] != "client_credentials")
            {
                return Json(HttpStatusCode.Unauthorized, new { error = "invalid_client" });
            }

            var token = $"token-{Interlocked.Increment(ref _tokensIssued)}";
            return Json(HttpStatusCode.OK, new { access_token = token, token_type = "Bearer", expires_in = TokenLifetimeSeconds });
        }

        if (request.Authorization is not { } auth || !auth.StartsWith("Bearer token-", StringComparison.Ordinal) || RevokedTokens.ContainsKey(auth["Bearer ".Length..]))
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        if (path == "/v1/orders" && request.Method == HttpMethod.Post)
        {
            return PlaceOrReplay(request);
        }

        if (path == "/v1/orders" && request.Method == HttpMethod.Get)
        {
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var mine = Orders.Values.Where(o => o.CustomerId == query["customerId"]).OrderByDescending(o => o.CreatedAt).ToList();
            var skip = int.Parse(query["skip"] ?? "0");
            var take = int.Parse(query["take"] ?? "20");
            return Json(HttpStatusCode.OK, new OrderListResponse(mine.Skip(skip).Take(take).ToList(), skip, take, mine.Count));
        }

        if (path.StartsWith("/v1/orders/", StringComparison.Ordinal) && Guid.TryParse(path["/v1/orders/".Length..], out var id))
        {
            return Orders.TryGetValue(id, out var order)
                ? Json(HttpStatusCode.OK, order)
                : Problem(HttpStatusCode.NotFound, "Order not found.", "No order " + id);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    /// <summary>POST /v1/orders: places the order, or replays the one its Idempotency-Key already
    /// placed. Public so an override can place an order and then "lose" the response.</summary>
    public HttpResponseMessage PlaceOrReplay(SeenRequest request)
    {
        var create = JsonSerializer.Deserialize<CreateOrderRequest>(request.Body, JsonSerializerOptions.Web)!;
        lock (Placed)
        {
            if (request.IdempotencyKey is { } key && ByIdempotencyKey.TryGetValue(key, out var replayed))
            {
                var replay = Json(HttpStatusCode.Created, replayed);
                replay.Headers.Add("Idempotent-Replayed", "true");
                return replay;
            }

            if (PriceSource is { } prices)
            {
                if (create.Items.Any(i => !prices.Products.ContainsKey(i.ProductId)))
                {
                    return Problem(HttpStatusCode.UnprocessableEntity, "Unknown product.", "internal-detail");
                }

                var changed = create.Items
                    .Select((item, line) => new PriceChange(line, item.ProductId, item.UnitPrice, prices.Products[item.ProductId].Price))
                    .Where(c => c.SubmittedPrice != c.CurrentPrice)
                    .ToList();
                if (changed.Count > 0)
                {
                    var refused = Json(HttpStatusCode.Conflict, new Dictionary<string, object?>
                    {
                        ["type"] = OrderProblemTypes.PriceChanged,
                        ["title"] = "Prices changed.",
                        ["status"] = 409,
                        ["detail"] = "internal-detail",
                        [OrderProblemExtensions.PriceChanges] = changed,
                    });
                    refused.Content.Headers.ContentType = new("application/problem+json");
                    return refused;
                }
            }

            Placed.Add(create);
            var order = new OrderResponse(
                Guid.NewGuid(),
                create.CustomerId,
                "Pending",
                create.Items.Sum(i => i.UnitPrice * i.Quantity),
                DateTimeOffset.UtcNow,
                create.Items.Select(i => new OrderLineItemResponse(i.ProductId, i.Quantity, i.UnitPrice)).ToList(),
                create.Shipping);
            Orders[order.OrderId] = order;
            if (request.IdempotencyKey is { } newKey)
            {
                ByIdempotencyKey[newKey] = order;
            }

            return Json(HttpStatusCode.Created, order);
        }
    }
}
