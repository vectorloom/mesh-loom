# Build context: repo root (see docs/coding-standards.md, "Docker build context") —
# this service's project references reach outside its own folder (seed-data, the
# repo-wide Directory.Build.props/Directory.Packages.props), so `context: .` at the
# repo root is required; do not build from services/inventory-api alone.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./
COPY seed-data/ seed-data/

COPY services/inventory-api/src/Inventory.Api/Inventory.Api.csproj services/inventory-api/src/Inventory.Api/
COPY services/inventory-api/src/Inventory.Domain/Inventory.Domain.csproj services/inventory-api/src/Inventory.Domain/
COPY services/inventory-api/src/Inventory.Contracts/Inventory.Contracts.csproj services/inventory-api/src/Inventory.Contracts/
COPY services/inventory-api/src/Inventory.Infrastructure/Inventory.Infrastructure.csproj services/inventory-api/src/Inventory.Infrastructure/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/inventory-api/src/Inventory.Api/Inventory.Api.csproj

COPY services/inventory-api/src/ services/inventory-api/src/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/inventory-api/src/Inventory.Api/Inventory.Api.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Inventory.Api.dll"]
