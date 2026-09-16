using Inventory.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;

namespace Inventory.Api.Tests;

/// <summary>
/// Boots one real SQL Server container (Testcontainers) for the whole test collection and
/// hosts Inventory.Api against it via WebApplicationFactory, per docs/coding-standards.md
/// ("Api.Tests for integration tests — WebApplicationFactory&lt;Program&gt; + Testcontainers").
/// Migrations run automatically because the factory runs in the Development environment,
/// same as it would locally; Zava seed data loads too, so tests that need a specific stock
/// level create their own dedicated product rather than depending on seed contents.
/// </summary>
public class InventoryApiFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly MsSqlContainer _sqlContainer = new MsSqlBuilder().Build();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configBuilder) =>
        {
            configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:InventoryDb"] = _sqlContainer.GetConnectionString(),
            });
        });
    }

    /// <summary>Runs <paramref name="action"/> against a fresh, DI-resolved DbContext scoped
    /// to the running application (same connection string, same model), and disposes the
    /// scope afterward.</summary>
    public async Task<TResult> WithDbContextAsync<TResult>(Func<InventoryDbContext, Task<TResult>> action)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return await action(db);
    }

    public string ConnectionString => _sqlContainer.GetConnectionString();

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
public class InventoryApiCollection : ICollectionFixture<InventoryApiFixture>
{
    public const string Name = "Inventory.Api integration tests";
}
