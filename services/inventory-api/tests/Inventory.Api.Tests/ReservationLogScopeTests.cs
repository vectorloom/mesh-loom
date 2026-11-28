using System.Net.Http.Json;
using Inventory.Contracts;
using Inventory.Infrastructure;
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

namespace Inventory.Api.Tests;

/// <summary>
/// Milestone 6 part 5: the reservation endpoints open an OrderId log scope, so every line written
/// while they run (EF Core's own included, which never names the order) can be found in Seq by
/// OrderId, and each writes one outcome line. No container: the host runs on EF Core InMemory
/// (the endpoints' behavior against SQL Server has its own tests), outside Development so no
/// migration runs, with a sink on the real Serilog pipeline.
/// </summary>
public sealed class ReservationLogScopeTests : IClassFixture<ReservationLogScopeTests.InMemoryInventoryApp>
{
    private readonly InMemoryInventoryApp _app;

    public ReservationLogScopeTests(InMemoryInventoryApp app) => _app = app;

    [Fact]
    public async Task Reserve_PutsOrderIdOnEveryLineItWrites_AndLogsItsOutcome()
    {
        var orderId = Guid.NewGuid();

        using var response = await _app.CreateInternalClient().PostAsJsonAsync(
            "/v1/reservations",
            new ReserveStockRequest(orderId, [new ReservationLineRequest(Guid.NewGuid(), 1)]));

        Assert.True(response.IsSuccessStatusCode || (int)response.StatusCode == 422, $"POST /v1/reservations: {(int)response.StatusCode}");
        var outcome = Assert.Single(_app.Logs.Written("Reservation for order {OrderId}"), e => Equals(LogEventCapture.OrderIdOf(e), orderId));
        Assert.Equal("InsufficientStock", outcome.Properties["ReservationOutcome"].ToString().Trim('"'));
        AssertEfLinesCarry(orderId);
    }

    [Fact]
    public async Task ReleaseByOrder_PutsOrderIdOnEveryLineItWrites_AndLogsItsOutcome()
    {
        var orderId = Guid.NewGuid();

        using var response = await _app.CreateInternalClient().PostAsync($"/v1/reservations/by-order/{orderId}/release", content: null);

        Assert.True(response.IsSuccessStatusCode, $"release: {(int)response.StatusCode}");
        Assert.Single(_app.Logs.Written("Release for order {OrderId}"), e => Equals(LogEventCapture.OrderIdOf(e), orderId));
        AssertEfLinesCarry(orderId);
    }

    /// <summary>EF Core's "Saved N entities" line (the InMemory counterpart of SQL Server's
    /// "Executed DbCommand") has no OrderId in its own template: it only has one through the scope.</summary>
    private void AssertEfLinesCarry(Guid orderId) =>
        Assert.Contains(_app.Logs.Written("Saved {count} entities"), e => Equals(LogEventCapture.OrderIdOf(e), orderId));

    public sealed class InMemoryInventoryApp : WebApplicationFactory<Program>
    {
        private const string InternalApiKey = "inventory-log-scope-tests-key";
        private readonly string _database = $"inventory-log-scope-{Guid.NewGuid()}";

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
                ["ConnectionStrings:InventoryDb"] = "Server=unused;Database=unused",
                ["InternalAuth:ApiKey"] = InternalApiKey,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<InventoryDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<InventoryDbContext>>();
                services.AddDbContext<InventoryDbContext>(options => options.UseInMemoryDatabase(_database, inMemory => inMemory.EnableNullChecks(false)));
                services.AddSingleton<ILogEventSink>(Logs);
            });
        }
    }
}
