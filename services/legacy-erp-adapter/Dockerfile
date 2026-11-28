# Build context: repo root (see docs/coding-standards.md, "Docker build context").
# Pinned (Milestone 6 part 5b, DockerfileImagesArePinnedTests): the SDK is global.json's version,
# runtime 10.0.15 (digest sha256:8c6edfb2...658d).
FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/legacy-erp-adapter/src/LegacyErp.Adapter/LegacyErp.Adapter.csproj services/legacy-erp-adapter/src/LegacyErp.Adapter/
COPY services/legacy-erp-adapter/src/LegacyErp.Contracts/LegacyErp.Contracts.csproj services/legacy-erp-adapter/src/LegacyErp.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/legacy-erp-adapter/src/LegacyErp.Adapter/LegacyErp.Adapter.csproj

COPY services/legacy-erp-adapter/src/ services/legacy-erp-adapter/src/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/legacy-erp-adapter/src/LegacyErp.Adapter/LegacyErp.Adapter.csproj -c Release -o /app

# Pinned (Milestone 6 part 5b): the 10.0.15 runtime, which carries the shared framework's patched
# System.Security.Cryptography.Pkcs (digest sha256:aac50cee...fc21).
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "LegacyErp.Adapter.dll"]
