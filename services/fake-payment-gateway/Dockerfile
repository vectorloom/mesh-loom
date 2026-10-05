# Build context: repo root (see docs/coding-standards.md, "Docker build context").
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./

COPY services/fake-payment-gateway/src/FakePaymentGateway/FakePaymentGateway.csproj services/fake-payment-gateway/src/FakePaymentGateway/
COPY services/fake-payment-gateway/src/FakePaymentGateway.Contracts/FakePaymentGateway.Contracts.csproj services/fake-payment-gateway/src/FakePaymentGateway.Contracts/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/BuildingBlocks.ServiceAuth.csproj services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/BuildingBlocks.Observability.csproj services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet restore services/fake-payment-gateway/src/FakePaymentGateway/FakePaymentGateway.csproj

COPY services/fake-payment-gateway/src/ services/fake-payment-gateway/src/
COPY services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/ services/shared-building-blocks/src/BuildingBlocks.ServiceAuth/
COPY services/shared-building-blocks/src/BuildingBlocks.Observability/ services/shared-building-blocks/src/BuildingBlocks.Observability/
RUN dotnet publish services/fake-payment-gateway/src/FakePaymentGateway/FakePaymentGateway.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "FakePaymentGateway.dll"]
