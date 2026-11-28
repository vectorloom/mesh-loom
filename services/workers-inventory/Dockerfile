# Build context: repo root (see docs/coding-standards.md, "Docker build context") -- this
# service references Inventory.Contracts plus three
# shared-building-blocks projects, all outside services/workers-inventory.
# Pinned (Milestone 6 part 5b, DockerfileImagesArePinnedTests): the SDK is global.json's version,
# runtime 10.0.15 (digest sha256:8c6edfb2...658d).
FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/workers-inventory/src/Workers.Inventory/Workers.Inventory.csproj services/workers-inventory/src/Workers.Inventory/
COPY services/inventory-api/src/Inventory.Contracts/Inventory.Contracts.csproj services/inventory-api/src/Inventory.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/BuildingBlocks.Messaging.csproj services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/Integration.EventBus.csproj services/shared-building-blocks/src/Integration.EventBus/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/workers-inventory/src/Workers.Inventory/Workers.Inventory.csproj

COPY services/workers-inventory/src/ services/workers-inventory/src/
COPY services/inventory-api/src/Inventory.Contracts/ services/inventory-api/src/Inventory.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/ services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/ services/shared-building-blocks/src/Integration.EventBus/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/workers-inventory/src/Workers.Inventory/Workers.Inventory.csproj -c Release -o /app

# Pinned (Milestone 6 part 5b): the 10.0.15 runtime, which carries the shared framework's patched
# System.Security.Cryptography.Pkcs (digest sha256:aac50cee...fc21).
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Workers.Inventory.dll"]
