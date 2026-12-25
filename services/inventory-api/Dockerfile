# Build context: repo root (see docs/coding-standards.md, "Docker build context") —
# this service's project references reach outside its own folder (seed-data, the
# repo-wide Directory.Build.props/Directory.Packages.props), so `context: .` at the
# repo root is required; do not build from services/inventory-api alone.
# Pinned (Milestone 6 part 5b, DockerfileImagesArePinnedTests): the SDK is global.json's version,
# runtime 10.0.16; tag@digest, which Renovate keeps current.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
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

# Pinned (Milestone 6 part 5b): the 10.0.16 runtime, which carries the shared framework's patched
# System.Security.Cryptography.Pkcs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Inventory.Api.dll"]
