# Build context: repo root (see docs/coding-standards.md, "Docker build context") -- the Storefront
# references Orders.Contracts and Inventory.Contracts plus two shared-building-blocks projects, all
# outside services/storefront-web.
# Both images are pinned to exact versions (Milestone 5; StorefrontHostingTests and, since
# Milestone 6 part 5b, DockerfileImagesArePinnedTests check it).
# Pinned (Milestone 6 part 5b, DockerfileImagesArePinnedTests): the SDK is global.json's version,
# runtime 10.0.15; tag@digest, which Renovate keeps current.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/storefront-web/src/Storefront.Web/Storefront.Web.csproj services/storefront-web/src/Storefront.Web/
COPY services/orders-api/src/Orders.Contracts/Orders.Contracts.csproj services/orders-api/src/Orders.Contracts/
COPY services/inventory-api/src/Inventory.Contracts/Inventory.Contracts.csproj services/inventory-api/src/Inventory.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/BuildingBlocks.Messaging.csproj services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
COPY services/shared-building-blocks/src/BuildingBlocks.Data/BuildingBlocks.Data.csproj services/shared-building-blocks/src/BuildingBlocks.Data/
RUN dotnet restore services/storefront-web/src/Storefront.Web/Storefront.Web.csproj

COPY services/storefront-web/src/ services/storefront-web/src/
COPY services/orders-api/src/Orders.Contracts/ services/orders-api/src/Orders.Contracts/
COPY services/inventory-api/src/Inventory.Contracts/ services/inventory-api/src/Inventory.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/ services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
COPY services/shared-building-blocks/src/BuildingBlocks.Data/ services/shared-building-blocks/src/BuildingBlocks.Data/
RUN dotnet publish services/storefront-web/src/Storefront.Web/Storefront.Web.csproj -c Release -o /app

# Pinned (Milestone 6 part 5b): the 10.0.15 runtime, which carries the shared framework's patched
# System.Security.Cryptography.Pkcs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Storefront.Web.dll"]
