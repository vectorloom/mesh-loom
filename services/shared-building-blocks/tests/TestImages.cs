namespace MeshLoom.Testing;

/// <summary>
/// The container images every Testcontainers fixture uses, pinned to the same tags as
/// infra/docker-compose.yml's x-images anchors so tests exercise exactly what the local stack
/// runs. Linked (not referenced) into each Api.Tests project, since the per-service solutions
/// share no test library. ComposeImagesMatchTestImagesTests (Orders.Api.Tests) fails if this
/// file and docker-compose.yml drift apart.
/// </summary>
internal static class TestImages
{
    /// <summary>Also the Service Bus emulator's own backing database, in compose and in tests.</summary>
    public const string MsSql = "mcr.microsoft.com/mssql/server:2022-CU28-ubuntu-22.04";

    public const string ServiceBusEmulator = "mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1";

    /// <summary>The community Event Grid emulator (docs/architecture.md sections 2 and 2b).</summary>
    public const string EventGridEmulator = "workleap/eventgridemulator:0.6.37";
}
