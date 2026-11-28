using System.Net.Http.Json;
using MeshLoom.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;
using Shipping.Contracts;
using Shipping.Infrastructure;

namespace Shipping.Api.Tests;

/// <summary>
/// Milestone 6 part 5: the shipment endpoints open an OrderId log scope, so every line written
/// while they run (EF Core's own included, which never names the order) can be found in Seq by
/// OrderId, and each writes one outcome line. No container: the host runs on EF Core InMemory
/// (the endpoints' behavior against SQL Server has its own tests), outside Development so no
/// migration runs, with a sink on the real Serilog pipeline.
/// </summary>
public sealed class ShipmentLogScopeTests : IClassFixture<ShipmentLogScopeTests.InMemoryShippingApp>
{
    private readonly InMemoryShippingApp _app;

    public ShipmentLogScopeTests(InMemoryShippingApp app) => _app = app;

    [Fact]
    public async Task Create_PutsOrderIdOnEveryLineItWrites_AndLogsItsOutcome()
    {
        var orderId = Guid.NewGuid();

        using var response = await _app.CreateInternalClient().PostAsJsonAsync(
            "/v1/shipments",
            new CreateShipmentRequest(orderId, "Grace Hopper", "1 Compiler Lane"));

        Assert.True(response.IsSuccessStatusCode, $"POST /v1/shipments: {(int)response.StatusCode}");
        Assert.Single(_app.Logs.Written("Shipment {ShipmentId} for order {OrderId}"), e => Equals(LogEventCapture.OrderIdOf(e), orderId));
        AssertEfLinesCarry(orderId);
    }

    [Fact]
    public async Task CancelByOrder_PutsOrderIdOnEveryLineItWrites_AndLogsItsOutcome()
    {
        var orderId = Guid.NewGuid();

        using var response = await _app.CreateInternalClient().PostAsync($"/v1/shipments/by-order/{orderId}/cancel", content: null);

        Assert.True(response.IsSuccessStatusCode, $"cancel: {(int)response.StatusCode}");
        Assert.Single(_app.Logs.Written("Cancellation for order {OrderId}"), e => Equals(LogEventCapture.OrderIdOf(e), orderId));
        AssertEfLinesCarry(orderId);
    }

    /// <summary>EF Core's "Saved N entities" line (the InMemory counterpart of SQL Server's
    /// "Executed DbCommand") has no OrderId in its own template: it only has one through the scope.</summary>
    private void AssertEfLinesCarry(Guid orderId) =>
        Assert.Contains(_app.Logs.Written("Saved {count} entities"), e => Equals(LogEventCapture.OrderIdOf(e), orderId));

    public sealed class InMemoryShippingApp : WebApplicationFactory<Program>
    {
        private const string InternalApiKey = "shipping-log-scope-tests-key";
        private readonly string _database = $"shipping-log-scope-{Guid.NewGuid()}";

        public LogEventCapture Logs { get; } = new();

        public HttpClient CreateInternalClient()
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
            return client;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Program.cs refuses to start without one; nothing connects to it.
                ["ConnectionStrings:ShippingDb"] = "Server=unused;Database=unused",
                ["InternalAuth:ApiKey"] = InternalApiKey,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<ShippingDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<ShippingDbContext>>();
                services.AddDbContext<ShippingDbContext>(options => options.UseInMemoryDatabase(_database, inMemory => inMemory.EnableNullChecks(false)));
                services.AddSingleton<ILogEventSink>(Logs);
            });
        }
    }
}
