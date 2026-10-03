using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Networks;
using MeshLoom.Testing;
using Testcontainers.MsSql;
using Testcontainers.ServiceBus;

namespace OrderFulfillment.Tests;

/// <summary>
/// The pinned Service Bus emulator with the repo's Config.json, backed by the pinned mssql image
/// (the same shape as Orders.Api.Tests' fixture), for the envelope compatibility guards.
/// </summary>
public sealed class ServiceBusEmulatorFixture : IAsyncLifetime
{
    private const string DbAlias = "servicebus-db";
    private const string DbPassword = "Test-only-Sb-Emulator-Db-1";

    private readonly INetwork _network;
    private readonly MsSqlContainer _db;
    private readonly ServiceBusContainer _serviceBus;

    public ServiceBusEmulatorFixture()
    {
        _network = new NetworkBuilder().Build();
        _db = new MsSqlBuilder(TestImages.MsSql)
            .WithPassword(DbPassword)
            .WithNetwork(_network)
            .WithNetworkAliases(DbAlias)
            .Build();
        _serviceBus = new ServiceBusBuilder(TestImages.ServiceBusEmulator)
            .WithAcceptLicenseAgreement(true)
            .WithMsSqlContainer(_network, _db, DbAlias, DbPassword)
            .WithConfig(Path.Combine(AppContext.BaseDirectory, "servicebus-config", "Config.json"))
            .Build();
    }

    public string ConnectionString => _serviceBus.GetConnectionString();

    public string AdminConnectionString => _serviceBus.GetHttpConnectionString();

    public Task InitializeAsync() => _serviceBus.StartAsync();

    public async Task DisposeAsync()
    {
        await _serviceBus.DisposeAsync();
        await _db.DisposeAsync();
        await _network.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class ServiceBusEmulatorCollection : ICollectionFixture<ServiceBusEmulatorFixture>
{
    public const string Name = "Service Bus emulator";
}
