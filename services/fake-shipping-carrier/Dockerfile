# Build context: repo root (see docs/coding-standards.md, "Docker build context").
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/fake-shipping-carrier/src/FakeShippingCarrier/FakeShippingCarrier.csproj services/fake-shipping-carrier/src/FakeShippingCarrier/
COPY services/fake-shipping-carrier/src/FakeShippingCarrier.Contracts/FakeShippingCarrier.Contracts.csproj services/fake-shipping-carrier/src/FakeShippingCarrier.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/fake-shipping-carrier/src/FakeShippingCarrier/FakeShippingCarrier.csproj

COPY services/fake-shipping-carrier/src/ services/fake-shipping-carrier/src/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/fake-shipping-carrier/src/FakeShippingCarrier/FakeShippingCarrier.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "FakeShippingCarrier.dll"]
