# Build context: repo root (see docs/coding-standards.md, "Docker build context") -- this
# service references Contracts projects from fake-shipping-carrier, shipping-api and
# orders-api plus three shared-building-blocks projects, all outside services/workers-shipping.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/workers-shipping/src/Workers.Shipping/Workers.Shipping.csproj services/workers-shipping/src/Workers.Shipping/
COPY services/fake-shipping-carrier/src/FakeShippingCarrier.Contracts/FakeShippingCarrier.Contracts.csproj services/fake-shipping-carrier/src/FakeShippingCarrier.Contracts/
COPY services/shipping-api/src/Shipping.Contracts/Shipping.Contracts.csproj services/shipping-api/src/Shipping.Contracts/
COPY services/orders-api/src/Orders.Contracts/Orders.Contracts.csproj services/orders-api/src/Orders.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/BuildingBlocks.Messaging.csproj services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/Integration.EventBus.csproj services/shared-building-blocks/src/Integration.EventBus/
RUN dotnet restore services/workers-shipping/src/Workers.Shipping/Workers.Shipping.csproj

COPY services/workers-shipping/src/ services/workers-shipping/src/
COPY services/fake-shipping-carrier/src/FakeShippingCarrier.Contracts/ services/fake-shipping-carrier/src/FakeShippingCarrier.Contracts/
COPY services/shipping-api/src/Shipping.Contracts/ services/shipping-api/src/Shipping.Contracts/
COPY services/orders-api/src/Orders.Contracts/ services/orders-api/src/Orders.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/ services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/ services/shared-building-blocks/src/Integration.EventBus/
RUN dotnet publish services/workers-shipping/src/Workers.Shipping/Workers.Shipping.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Workers.Shipping.dll"]
