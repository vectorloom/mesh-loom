namespace MeshLoom.Testing;

/// <summary>
/// The container images every Testcontainers fixture uses, pinned to the same tags as
/// infra/docker-compose.yml's x-images anchors, tag@digest, so tests exercise exactly what the
/// local stack runs. Renovate updates both files in the same pull request (renovate.json). Linked (not referenced) into each Api.Tests project, since the per-service solutions
/// share no test library. ComposeImagesMatchTestImagesTests (Orders.Api.Tests) fails if this
/// file and docker-compose.yml drift apart.
/// </summary>
internal static class TestImages
{
    /// <summary>Also the Service Bus emulator's own backing database, in compose and in tests.</summary>
    public const string MsSql = "mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04@sha256:11927f5edc5122658e90b3a80ee36e8aef779310bf771415c1d89271859c73fd";

    public const string ServiceBusEmulator = "mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1@sha256:5a96d893b245031740f7d46e0fe5ff282d24b78c4b7d761dd57590f3f010a9b3";

    /// <summary>The community Event Grid emulator (docs/architecture.md sections 2 and 2b).</summary>
    public const string EventGridEmulator = "workleap/eventgridemulator:0.6.37@sha256:a366e9bf0c73979311654d98f4cb91f85e35cddd8333821f5a5029692b6002bb";
}
