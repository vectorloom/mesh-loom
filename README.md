# mesh-loom

This repository demonstrates a layered, event-driven order-processing sample built around a single solution per independently deployable service. The project deliberately separates domain entities from wire-format contracts, keeps each data-owning service isolated in its own database and solution, and uses local Docker infrastructure to model the production interactions without coupling all services into a single monolith.

## Run the local infrastructure

From the repository root:

```bash
docker compose -f infra/docker-compose.yml up --build
```

The compose stack exposes the following local development endpoints:

- Seq UI: http://localhost:8080
- Seq ingestion: tcp://localhost:5341
- Aspire Dashboard: http://localhost:18888
- Aspire OTLP endpoint: http://localhost:18889
- Service Bus emulator connection string: `Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true`

### Enterprise Systems services (Milestone 1)

Each has its own Swagger UI at `/swagger`; see [docs/architecture.md](docs/architecture.md) section 5 for the full endpoint list.

| Service | URL |
|---|---|
| Inventory.Api | http://localhost:5101 |
| Shipping.Api | http://localhost:5102 |
| LegacyErp.Adapter | http://localhost:5103 |
| FakePaymentGateway | http://localhost:5104 |
| FakeShippingCarrier | http://localhost:5105 |

Inventory.Api and Shipping.Api each connect to their own SQL Server database (`InventoryDb`, `ShippingDb`) via their own least-privilege login, created by the one-shot `sql-init` job — see `infra/sql-init/init-databases.sql`. These are local-only demo credentials, not real secrets, matching the existing `MSSQL_SA_PASSWORD` convention below.

## Repository layout

This repo uses one solution per service rather than a single root solution. Each service is intentionally isolated so it can be opened, built, and tested independently. The design split is:

- Domain: EF Core entities, business rules, and service-owned state.
- Contracts: DTOs used for public API boundaries and cross-service interoperability.
- Infrastructure: data access, persistence, and integration-specific plumbing.
- Api: the HTTP-facing entry point for a bounded context.

See [docs/architecture.md](docs/architecture.md) and [docs/coding-standards.md](docs/coding-standards.md) for the design rationale and repo conventions.
