using System.Net;
using System.Net.Http.Json;
using BuildingBlocks.Observability;
using MeshLoom.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Orders.Contracts;
using Serilog.Core;

namespace Orders.Api.Tests;

/// <summary>
/// The FraudCheck feature flag through POST /v1/orders (Milestone 7): on (appsettings.json's
/// default) a first-time customer over 1000 is PendingReview; off, the same order is Pending and
/// its OrderPlaced says RequiresReview = false; missing, the rule still runs (fails closed) and
/// FraudCheckFlagMissing is logged once. The flag is flipped on the running host, so these also
/// prove it is read per request. The host is shared, so each test puts the flag back.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class FraudCheckFlagTests(OrdersApiFixture fixture)
{
    private const string FlagKey = "FeatureManagement:FraudCheck";
    private const decimal HighValue = 1500m;

    [Fact]
    public async Task FlagOn_AFirstTimeCustomerOver1000_IsPendingReview_TaggedEnabled()
    {
        using var metrics = new MetricCapture(BusinessMetrics.MeterName);
        var client = await fixture.CreateAuthorizedClientAsync();

        var created = await PlaceAsync(client, HighValue);

        Assert.Equal("PendingReview", created.Status);
        Assert.Contains(Placed(metrics), m => m.Tags == "requires_review=True,fraud_check=enabled");
    }

    [Fact]
    public async Task FlagOff_TheSameOrder_IsPending_WithRequiresReviewFalse_AndTheSkipIsLogged()
    {
        using var metrics = new MetricCapture(BusinessMetrics.MeterName);
        var client = await fixture.CreateAuthorizedClientAsync();

        fixture.SetConfiguration(FlagKey, "false");
        try
        {
            var created = await PlaceAsync(client, HighValue);

            Assert.Equal("Pending", created.Status);
            // RequiresReview = false routes it to order-placed-trigger, so fulfillment starts.
            var message = await fixture.ReceiveFromOrderPlacedTriggerAsync(created.OrderId.ToString(), TimeSpan.FromSeconds(30));
            Assert.NotNull(message);
            Assert.Matches(@"""requiresReview"":\s*false", message.Body.ToString());
            Assert.Contains(Placed(metrics), m => m.Tags == "requires_review=False,fraud_check=disabled");
            var skipped = Assert.Single(fixture.Logs.Written("FraudCheckSkipped:"), e => Equals(LogEventCapture.OrderIdOf(e), created.OrderId));
            Assert.Equal(Serilog.Events.LogEventLevel.Information, skipped.Level);
        }
        finally
        {
            fixture.SetConfiguration(FlagKey, "true");
        }
    }

    [Fact]
    public async Task ChangingTheFlagAtRuntime_ChangesTheNextRequest()
    {
        var client = await fixture.CreateAuthorizedClientAsync();

        var before = await PlaceAsync(client, HighValue);
        fixture.SetConfiguration(FlagKey, "false");
        OrderResponse during;
        try
        {
            during = await PlaceAsync(client, HighValue);
        }
        finally
        {
            fixture.SetConfiguration(FlagKey, "true");
        }

        var after = await PlaceAsync(client, HighValue);

        Assert.Equal(["PendingReview", "Pending", "PendingReview"], new[] { before.Status, during.Status, after.Status });
    }

    [Fact]
    public async Task AReplay_ReturnsTheFirstResponse_EvenIfTheFlagChangedInBetween()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var request = Request(NewCustomer(), HighValue);
        var key = $"flag-replay-{Guid.NewGuid():N}";

        var first = await PostAsync(client, request, key);
        fixture.SetConfiguration(FlagKey, "false");
        HttpResponseMessage replay;
        try
        {
            replay = await PostAsync(client, request, key);
        }
        finally
        {
            fixture.SetConfiguration(FlagKey, "true");
        }

        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        Assert.Equal("PendingReview", (await replay.Content.ReadFromJsonAsync<OrderResponse>())!.Status);
    }

    /// <summary>A host of its own whose appsettings.json files have no FeatureManagement:FraudCheck
    /// (the flag deleted, as an operator might): the rule still runs, and the warning is logged
    /// once for the whole process (at startup), not per order.</summary>
    [Fact]
    public async Task FlagMissing_TheRuleStillRuns_TaggedMissing_AndTheWarningIsLoggedOnce()
    {
        using var metrics = new MetricCapture(BusinessMetrics.MeterName);
        var logs = new LogEventCapture();
        await using var withoutFlag = fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => WithoutKey.Apply(configuration, FlagKey));
            builder.ConfigureTestServices(services => services.AddSingleton<ILogEventSink>(logs));
        });
        var client = withoutFlag.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await fixture.CreateAuthorizedClientAsync()).DefaultRequestHeaders.Authorization;

        var first = await PlaceAsync(client, HighValue);
        var second = await PlaceAsync(client, HighValue);

        Assert.Equal("PendingReview", first.Status);
        Assert.Equal("PendingReview", second.Status);
        Assert.Single(logs.Written("FraudCheckFlagMissing:"));
        Assert.Equal(2, Placed(metrics).Count(m => m.Tags == "requires_review=True,fraud_check=missing"));
    }

    private static List<(string Name, double Value, string Tags)> Placed(MetricCapture metrics) =>
        metrics.Measurements.Where(m => m.Name == BusinessMetrics.OrdersPlacedName).ToList();

    private async Task<OrderResponse> PlaceAsync(HttpClient client, decimal total)
    {
        var response = await client.PostAsJsonAsync("/v1/orders", Request(NewCustomer(), total));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OrderResponse>())!;
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, CreateOrderRequest request, string key)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/v1/orders") { Content = JsonContent.Create(request) };
        message.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(message);
    }

    private static string NewCustomer() => $"fraud-flag-{Guid.NewGuid():N}";

    private CreateOrderRequest Request(string customerId, decimal total) => new(
        customerId,
        [fixture.Inventory.Line(total, 1)],
        TestOrderData.PaymentMethodToken,
        TestOrderData.Shipping);

    /// <summary>Replaces each appsettings JSON source with one that drops a key (and everything
    /// under it) after loading, so the key is truly absent, not set to null.</summary>
    private sealed class WithoutKey(JsonConfigurationSource inner, string key) : IConfigurationSource
    {
        public static void Apply(IConfigurationBuilder configuration, string key)
        {
            for (var i = 0; i < configuration.Sources.Count; i++)
            {
                if (configuration.Sources[i] is JsonConfigurationSource json)
                {
                    configuration.Sources[i] = new WithoutKey(json, key);
                }
            }
        }

        public IConfigurationProvider Build(IConfigurationBuilder builder)
        {
            inner.EnsureDefaults(builder);
            return new Provider(inner, key);
        }

        private sealed class Provider(JsonConfigurationSource source, string key) : JsonConfigurationProvider(source)
        {
            public override void Load(Stream stream)
            {
                base.Load(stream);
                foreach (var name in Data.Keys.Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase) || k.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    Data.Remove(name);
                }
            }
        }
    }
}
