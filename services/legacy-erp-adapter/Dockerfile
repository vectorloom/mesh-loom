# Build context: repo root (see docs/coding-standards.md, "Docker build context").
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/legacy-erp-adapter/src/LegacyErp.Adapter/LegacyErp.Adapter.csproj services/legacy-erp-adapter/src/LegacyErp.Adapter/
COPY services/legacy-erp-adapter/src/LegacyErp.Contracts/LegacyErp.Contracts.csproj services/legacy-erp-adapter/src/LegacyErp.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/legacy-erp-adapter/src/LegacyErp.Adapter/LegacyErp.Adapter.csproj

COPY services/legacy-erp-adapter/src/ services/legacy-erp-adapter/src/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/legacy-erp-adapter/src/LegacyErp.Adapter/LegacyErp.Adapter.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "LegacyErp.Adapter.dll"]
