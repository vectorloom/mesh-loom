# Build context: repo root (see docs/coding-standards.md, "Docker build context") -- this
# service references Orders.Contracts plus three shared-building-blocks projects, all outside
# services/order-fulfillment-orchestrator.
# Pinned (Milestone 6 part 5b, DockerfileImagesArePinnedTests): the SDK is global.json's version,
# runtime 10.0.15; tag@digest, which Renovate keeps current.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/order-fulfillment-orchestrator/src/OrderFulfillment.Orchestrator/OrderFulfillment.Orchestrator.csproj services/order-fulfillment-orchestrator/src/OrderFulfillment.Orchestrator/
COPY services/orders-api/src/Orders.Contracts/Orders.Contracts.csproj services/orders-api/src/Orders.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/BuildingBlocks.Messaging.csproj services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/Integration.EventBus.csproj services/shared-building-blocks/src/Integration.EventBus/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/order-fulfillment-orchestrator/src/OrderFulfillment.Orchestrator/OrderFulfillment.Orchestrator.csproj

COPY services/order-fulfillment-orchestrator/src/ services/order-fulfillment-orchestrator/src/
COPY services/orders-api/src/Orders.Contracts/ services/orders-api/src/Orders.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/ services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/ services/shared-building-blocks/src/Integration.EventBus/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/order-fulfillment-orchestrator/src/OrderFulfillment.Orchestrator/OrderFulfillment.Orchestrator.csproj -c Release -o /home/site/wwwroot

# The Functions host (v4) with the .NET 10 isolated worker runtime, pinned like every other image.
# 4.1055.150-0 (pinned in Milestone 4) carried .NET 10.0.12; Milestone 6 part 5b moved to
# 4.1055.300-12, the newest build of the same host line, which carries 10.0.15. The host
# listens on port 80; curl is in the image.
FROM mcr.microsoft.com/azure-functions/dotnet-isolated:4.1055.300-12-dotnet-isolated10.0@sha256:b3594abc530ed0d1d2b8da6b72cbfb2f8193c5faa08c7866674ff23e4cfdb8f1 AS runtime
ENV AzureWebJobsScriptRoot=/home/site/wwwroot \
    AzureFunctionsJobHost__Logging__Console__IsEnabled=true
COPY --from=build /home/site/wwwroot /home/site/wwwroot
EXPOSE 80
