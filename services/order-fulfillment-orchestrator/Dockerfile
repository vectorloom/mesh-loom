# Build context: repo root (see docs/coding-standards.md, "Docker build context") -- this
# service references Orders.Contracts plus three shared-building-blocks projects, all outside
# services/order-fulfillment-orchestrator.
# Pinned (Milestone 6 part 5b, DockerfileImagesArePinnedTests): the SDK is global.json's version,
# runtime 10.0.16; tag@digest, which Renovate keeps current.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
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
# 4.1055.300-12 (10.0.15), and the 10.0.16 security update to 4.1055.300-19, the newest build of
# the same host line. The host listens on port 80; curl is in the image.
FROM mcr.microsoft.com/azure-functions/dotnet-isolated:4.1055.300-19-dotnet-isolated10.0@sha256:ef956fd6ef787f5a113b605f3dd1783c8a44c6e3665cc23114df86e47526eea6 AS runtime
ENV AzureWebJobsScriptRoot=/home/site/wwwroot \
    AzureFunctionsJobHost__Logging__Console__IsEnabled=true
COPY --from=build /home/site/wwwroot /home/site/wwwroot
EXPOSE 80
