# Build context: repo root (see docs/coding-standards.md, "Docker build context") -- the Storefront
# references Orders.Contracts and Inventory.Contracts plus two shared-building-blocks projects, all
# outside services/storefront-web.
# Both images are pinned to exact versions (Milestone 5; StorefrontHostingTests checks it): the SDK
# satisfies global.json (10.0.303, rollForward latestFeature), the runtime matches the 10.0.12
# packages.
FROM mcr.microsoft.com/dotnet/sdk:10.0.401 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/storefront-web/src/Storefront.Web/Storefront.Web.csproj services/storefront-web/src/Storefront.Web/
COPY services/orders-api/src/Orders.Contracts/Orders.Contracts.csproj services/orders-api/src/Orders.Contracts/
COPY services/inventory-api/src/Inventory.Contracts/Inventory.Contracts.csproj services/inventory-api/src/Inventory.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/BuildingBlocks.Messaging.csproj services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/storefront-web/src/Storefront.Web/Storefront.Web.csproj

COPY services/storefront-web/src/ services/storefront-web/src/
COPY services/orders-api/src/Orders.Contracts/ services/orders-api/src/Orders.Contracts/
COPY services/inventory-api/src/Inventory.Contracts/ services/inventory-api/src/Inventory.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/ services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/storefront-web/src/Storefront.Web/Storefront.Web.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0.12 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Storefront.Web.dll"]
