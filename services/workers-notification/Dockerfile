# Build context: repo root (see docs/coding-standards.md, "Docker build context") -- this
# service references two shared-building-blocks projects outside services/workers-notification
# (BuildingBlocks.Messaging for the host shape, which brings BuildingBlocks.ServiceAuth with it,
# and Integration.EventBus for the notification contract).
# Pinned (Milestone 6 part 5b, DockerfileImagesArePinnedTests): the SDK is global.json's version,
# runtime 10.0.16; tag@digest, which Renovate keeps current.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/workers-notification/src/Workers.Notification/Workers.Notification.csproj services/workers-notification/src/Workers.Notification/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/BuildingBlocks.Messaging.csproj services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/Integration.EventBus.csproj services/shared-building-blocks/src/Integration.EventBus/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/workers-notification/src/Workers.Notification/Workers.Notification.csproj

COPY services/workers-notification/src/ services/workers-notification/src/
COPY services/shared-building-blocks/src/BuildingBlocks.Messaging/ services/shared-building-blocks/src/BuildingBlocks.Messaging/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/Integration.EventBus/ services/shared-building-blocks/src/Integration.EventBus/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/workers-notification/src/Workers.Notification/Workers.Notification.csproj -c Release -o /app

# Pinned (Milestone 6 part 5b): the 10.0.16 runtime, which carries the shared framework's patched
# System.Security.Cryptography.Pkcs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Workers.Notification.dll"]
