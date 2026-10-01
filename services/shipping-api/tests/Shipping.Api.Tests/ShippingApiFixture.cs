using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MeshLoom.Testing;
using Testcontainers.MsSql;

namespace Shipping.Api.Tests;

public class ShippingApiFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly MsSqlContainer _sqlContainer = new MsSqlBuilder(TestImages.MsSql).Build();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configBuilder) =>
        {
            configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ShippingDb"] = _sqlContainer.GetConnectionString(),
                ["InternalAuth:ApiKey"] = InternalApiKey,
            });
        });
    }

    /// <summary>Test-only value for InternalAuth:ApiKey (the real one comes from user-secrets or
    /// infra/.env and is never committed).</summary>
    public const string InternalApiKey = "shipping-api-tests-internal-key";

    /// <summary>An HttpClient carrying X-Internal-Api-Key, the way the Processing-layer workers
    /// call this service's state-changing endpoints.</summary>
    public HttpClient CreateInternalClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
        return client;
    }

    /// <summary>Runs <paramref name="action"/> against a fresh, DI-resolved DbContext scoped to
    /// the running application, and disposes the scope afterward.</summary>
    public async Task<TResult> WithDbContextAsync<TResult>(Func<Shipping.Infrastructure.ShippingDbContext, Task<TResult>> action)
    {
        using var scope = Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<Shipping.Infrastructure.ShippingDbContext>());
    }

    public async Task WithDbContextAsync(Func<Shipping.Infrastructure.ShippingDbContext, Task> action)
    {
        using var scope = Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<Shipping.Infrastructure.ShippingDbContext>());
    }

    async Task IAsyncLifetime.InitializeAsync()
    {
        await _sqlContainer.StartAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await _sqlContainer.DisposeAsync();
        await base.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public class ShippingApiCollection : ICollectionFixture<ShippingApiFixture>
{
    public const string Name = "Shipping.Api integration tests";
}
