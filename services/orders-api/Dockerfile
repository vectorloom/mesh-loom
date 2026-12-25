# Build context: repo root (see docs/coding-standards.md, "Docker build context") -- this
# service's project references reach outside its own folder (Directory.Build.props/
# Directory.Packages.props, and -- for the first time in this repo -- another solution's project,
# shared-building-blocks/src/Integration.EventBus), so `context: .` at the repo root is required;
# do not build from services/orders-api alone.
# Pinned (Milestone 6 part 5b, DockerfileImagesArePinnedTests): the SDK is global.json's version,
# runtime 10.0.16; tag@digest, which Renovate keeps current.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/orders-api/src/Orders.Api/Orders.Api.csproj services/orders-api/src/Orders.Api/
COPY services/orders-api/src/Orders.Domain/Orders.Domain.csproj services/orders-api/src/Orders.Domain/
COPY services/orders-api/src/Orders.Contracts/Orders.Contracts.csproj services/orders-api/src/Orders.Contracts/
COPY services/orders-api/src/Orders.Infrastructure/Orders.Infrastructure.csproj services/orders-api/src/Orders.Infrastructure/
COPY services/inventory-api/src/Inventory.Contracts/Inventory.Contracts.csproj services/inventory-api/src/Inventory.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/BuildingBlocks.Messaging.csproj services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/Integration.EventBus.csproj services/shared-building-blocks/src/Integration.EventBus/
COPY services/shared-building-blocks/src/Processing.Rules/Processing.Rules.csproj services/shared-building-blocks/src/Processing.Rules/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
COPY services/shared-building-blocks/src/BuildingBlocks.Data/BuildingBlocks.Data.csproj services/shared-building-blocks/src/BuildingBlocks.Data/
RUN dotnet restore services/orders-api/src/Orders.Api/Orders.Api.csproj

COPY services/orders-api/src/ services/orders-api/src/
COPY services/inventory-api/src/Inventory.Contracts/ services/inventory-api/src/Inventory.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/ services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/ services/shared-building-blocks/src/Integration.EventBus/
COPY services/shared-building-blocks/src/Processing.Rules/ services/shared-building-blocks/src/Processing.Rules/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
COPY services/shared-building-blocks/src/BuildingBlocks.Data/ services/shared-building-blocks/src/BuildingBlocks.Data/
RUN dotnet publish services/orders-api/src/Orders.Api/Orders.Api.csproj -c Release -o /app

# Pinned (Milestone 6 part 5b): the 10.0.16 runtime, which carries the shared framework's patched
# System.Security.Cryptography.Pkcs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Orders.Api.dll"]
