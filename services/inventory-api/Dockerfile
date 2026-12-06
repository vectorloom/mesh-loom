# Build context: repo root (see docs/coding-standards.md, "Docker build context") —
# this service's project references reach outside its own folder (seed-data, the
# repo-wide Directory.Build.props/Directory.Packages.props), so `context: .` at the
# repo root is required; do not build from services/inventory-api alone.
# Pinned (Milestone 6 part 5b, DockerfileImagesArePinnedTests): the SDK is global.json's version,
# runtime 10.0.15; tag@digest, which Renovate keeps current.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./
COPY seed-data/ seed-data/

COPY services/inventory-api/src/Inventory.Api/Inventory.Api.csproj services/inventory-api/src/Inventory.Api/
COPY services/inventory-api/src/Inventory.Domain/Inventory.Domain.csproj services/inventory-api/src/Inventory.Domain/
COPY services/inventory-api/src/Inventory.Contracts/Inventory.Contracts.csproj services/inventory-api/src/Inventory.Contracts/
COPY services/inventory-api/src/Inventory.Infrastructure/Inventory.Infrastructure.csproj services/inventory-api/src/Inventory.Infrastructure/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
COPY services/shared-building-blocks/src/BuildingBlocks.Data/BuildingBlocks.Data.csproj services/shared-building-blocks/src/BuildingBlocks.Data/
RUN dotnet restore services/inventory-api/src/Inventory.Api/Inventory.Api.csproj

COPY services/inventory-api/src/ services/inventory-api/src/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
COPY services/shared-building-blocks/src/BuildingBlocks.Data/ services/shared-building-blocks/src/BuildingBlocks.Data/
RUN dotnet publish services/inventory-api/src/Inventory.Api/Inventory.Api.csproj -c Release -o /app

# Pinned (Milestone 6 part 5b): the 10.0.15 runtime, which carries the shared framework's patched
# System.Security.Cryptography.Pkcs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Inventory.Api.dll"]
