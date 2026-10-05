# Build context: repo root (see docs/coding-standards.md, "Docker build context").
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/shipping-api/src/Shipping.Api/Shipping.Api.csproj services/shipping-api/src/Shipping.Api/
COPY services/shipping-api/src/Shipping.Domain/Shipping.Domain.csproj services/shipping-api/src/Shipping.Domain/
COPY services/shipping-api/src/Shipping.Contracts/Shipping.Contracts.csproj services/shipping-api/src/Shipping.Contracts/
COPY services/shipping-api/src/Shipping.Infrastructure/Shipping.Infrastructure.csproj services/shipping-api/src/Shipping.Infrastructure/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/shipping-api/src/Shipping.Api/Shipping.Api.csproj

COPY services/shipping-api/src/ services/shipping-api/src/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/shipping-api/src/Shipping.Api/Shipping.Api.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Shipping.Api.dll"]
