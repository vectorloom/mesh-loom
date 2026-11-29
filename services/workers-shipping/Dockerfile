# Build context: repo root (see docs/coding-standards.md, "Docker build context") -- this
# service references Contracts projects from fake-shipping-carrier and shipping-api plus three
# shared-building-blocks projects, all outside services/workers-shipping.
# Pinned (Milestone 6 part 5b, DockerfileImagesArePinnedTests): the SDK is global.json's version,
# runtime 10.0.15; tag@digest, which Renovate keeps current.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/workers-shipping/src/Workers.Shipping/Workers.Shipping.csproj services/workers-shipping/src/Workers.Shipping/
COPY services/fake-shipping-carrier/src/FakeShippingCarrier.Contracts/FakeShippingCarrier.Contracts.csproj services/fake-shipping-carrier/src/FakeShippingCarrier.Contracts/
COPY services/shipping-api/src/Shipping.Contracts/Shipping.Contracts.csproj services/shipping-api/src/Shipping.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/BuildingBlocks.Messaging.csproj services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/Integration.EventBus.csproj services/shared-building-blocks/src/Integration.EventBus/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/workers-shipping/src/Workers.Shipping/Workers.Shipping.csproj

COPY services/workers-shipping/src/ services/workers-shipping/src/
COPY services/fake-shipping-carrier/src/FakeShippingCarrier.Contracts/ services/fake-shipping-carrier/src/FakeShippingCarrier.Contracts/
COPY services/shipping-api/src/Shipping.Contracts/ services/shipping-api/src/Shipping.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/ services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/ services/shared-building-blocks/src/Integration.EventBus/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/workers-shipping/src/Workers.Shipping/Workers.Shipping.csproj -c Release -o /app

# Pinned (Milestone 6 part 5b): the 10.0.15 runtime, which carries the shared framework's patched
# System.Security.Cryptography.Pkcs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Workers.Shipping.dll"]
