using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace OrderFulfillment.Tests.EndToEnd;

/// <summary>
/// An xUnit fact that runs only with MESHLOOM_E2E=1, against the running docker-compose stack
/// (build-all.sh runs this category in a pass of its own when the variable is set). Tagged
/// Category=E2E so the normal pass can filter it out.
/// </summary>
public sealed class E2EFactAttribute : FactAttribute
{
    public const string Variable = "MESHLOOM_E2E";

    public E2EFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(Variable) != "1")
        {
            Skip = $"End-to-end test against the compose stack; set {Variable}=1 to run it (docs/architecture.md section 10).";
        }
    }
}

/// <summary>
/// Clients for the compose stack's published ports (overridable with MESHLOOM_E2E_* variables).
/// The internal API key comes from MESHLOOM_E2E_INTERNAL_API_KEY or, failing that, the gitignored
/// infra/.env compose itself reads. Nothing here is committed.
/// </summary>
public sealed class ComposeStack : IDisposable
{
    public static readonly TimeSpan SagaTimeout = TimeSpan.FromSeconds(90);

    private const string PaymentMethodToken = "pm_e2e_visa_4242424242424242";

    private readonly HttpClient _orders = new() { BaseAddress = Url("ORDERS", "http://localhost:5106") };
    private readonly HttpClient _inventory = new() { BaseAddress = Url("INVENTORY", "http://localhost:5101") };
    private readonly HttpClient _shipping = new() { BaseAddress = Url("SHIPPING", "http://localhost:5102") };
    private readonly HttpClient _gateway = new() { BaseAddress = Url("GATEWAY", "http://localhost:5104") };

    public ComposeStack()
    {
        var key = Environment.GetEnvironmentVariable("MESHLOOM_E2E_INTERNAL_API_KEY") ?? InternalKeyFromDotEnv();
        _inventory.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, key);
        _gateway.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, key);
    }

    public async Task AuthenticateAsync()
    {
        using var response = await _orders.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "partner-storefront",
            ["client_secret"] = "local-dev-secret-1",
        }));
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString();
        _orders.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <summary>The products with stock, priciest first.</summary>
    public async Task<IReadOnlyList<Product>> ProductsAsync()
    {
        var page = await _inventory.GetFromJsonAsync<JsonElement>("/v1/products?take=100");
        return page.GetProperty("items").EnumerateArray()
            .Select(p => new Product(p.GetProperty("id").GetGuid(), p.GetProperty("price").GetDecimal(), p.GetProperty("stockLevel").GetInt32()))
            .Where(p => p.Stock > 0)
            .OrderByDescending(p => p.Price)
            .ToList();
    }

    public async Task<int> StockAsync(Guid productId) =>
        (await _inventory.GetFromJsonAsync<JsonElement>($"/v1/products/{productId}")).GetProperty("stockLevel").GetInt32();

    public async Task<Guid> PlaceOrderAsync(string customerId, Product product, int quantity)
    {
        using var response = await _orders.PostAsJsonAsync("/v1/orders", new
        {
            customerId,
            items = new[] { new { productId = product.Id, quantity, unitPrice = product.Price } },
            paymentMethodToken = PaymentMethodToken,
            shipping = new { recipientName = "E2E Tester", address = "1 Secret Lane, Springfield" },
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("orderId").GetGuid();
    }

    public async Task<string> StatusAsync(Guid orderId) =>
        (await _orders.GetFromJsonAsync<JsonElement>($"/v1/orders/{orderId}")).GetProperty("status").GetString()!;

    /// <summary>Polls until the order reaches one of <paramref name="terminal"/>, and returns it.</summary>
    public async Task<string> WaitForStatusAsync(Guid orderId, params string[] terminal)
    {
        var deadline = DateTime.UtcNow + SagaTimeout;
        string status;
        do
        {
            status = await StatusAsync(orderId);
            if (terminal.Contains(status))
            {
                return status;
            }

            await Task.Delay(500);
        }
        while (DateTime.UtcNow < deadline);

        throw new TimeoutException($"Order {orderId} was still {status} after {SagaTimeout}.");
    }

    /// <summary>GET /v1/reservations?orderId= (internal key); null when the order has none.</summary>
    public async Task<JsonElement?> ReservationAsync(Guid orderId)
    {
        using var response = await _inventory.GetAsync($"/v1/reservations?orderId={orderId}");
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>GET /v1/charges?orderId= on FakePaymentGateway (internal key): every charge,
    /// including a Voided tombstone, with its status as the enum's number.</summary>
    public async Task<IReadOnlyList<JsonElement>> ChargesAsync(Guid orderId) =>
        (await _gateway.GetFromJsonAsync<JsonElement>($"/v1/charges?orderId={orderId}")).EnumerateArray().ToList();

    public async Task<JsonElement> ShipmentAsync(Guid orderId) =>
        await _shipping.GetFromJsonAsync<JsonElement>($"/v1/shipments/{orderId}");

    public void Dispose()
    {
        _orders.Dispose();
        _inventory.Dispose();
        _shipping.Dispose();
        _gateway.Dispose();
    }

    private static Uri Url(string service, string fallback) =>
        new(Environment.GetEnvironmentVariable($"MESHLOOM_E2E_{service}_URL") ?? fallback);

    private static string InternalKeyFromDotEnv()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build-all.sh")))
        {
            directory = directory.Parent;
        }

        var dotEnv = directory is null ? null : Path.Combine(directory.FullName, "infra", ".env");
        var line = dotEnv is not null && File.Exists(dotEnv)
            ? File.ReadLines(dotEnv).FirstOrDefault(l => l.StartsWith("INTERNAL_API_KEY=", StringComparison.Ordinal))
            : null;
        return line?["INTERNAL_API_KEY=".Length..].Trim()
            ?? throw new InvalidOperationException("Set MESHLOOM_E2E_INTERNAL_API_KEY, or fill in INTERNAL_API_KEY in infra/.env.");
    }
}

public sealed record Product(Guid Id, decimal Price, int Stock);
