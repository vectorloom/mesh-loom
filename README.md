# mesh-loom

This repository demonstrates a layered, event-driven order-processing sample built around a single solution per independently deployable service. The project deliberately separates domain entities from wire-format contracts, keeps each data-owning service isolated in its own database and solution, and uses local Docker infrastructure to model the production interactions without coupling all services into a single monolith.

## Run the local infrastructure

From the repository root:

```bash
cp infra/.env.example infra/.env   # then fill in every required value -- see "Required secrets"
docker compose -f infra/docker-compose.yml up --build
```

The SQL logins are created once, when the SQL Server volume is first initialized. If you change any database password in `infra/.env` afterwards (or are upgrading from before Milestone 3b, when the passwords were hard-coded), recreate the volumes, which deletes all local data:

```bash
docker compose -f infra/docker-compose.yml down -v
```

The compose stack exposes the following local development endpoints:

- Seq UI: http://localhost:8080
- Seq ingestion: tcp://localhost:5341
- Aspire Dashboard: http://localhost:18888
- Aspire OTLP endpoint: http://localhost:18889
- Service Bus emulator connection string: `Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true`
- Event Grid emulator (namespace endpoint): http://localhost:6500. Orders.Api publishes CloudEvents to the namespace topic `order-events`, which has a pull (queue) subscription `notifications` and a push subscription to the analytics stand-in below (`infra/eventgrid-config/appsettings.json`). Use the `Azure.Messaging.EventGrid.Namespaces` clients with any `AzureKeyCredential`; the emulator ignores the key. It keeps events in memory only, so restarting it loses pending ones. See [docs/architecture.md](docs/architecture.md) sections 2 and 2b.
- Analytics sink (an HTTP echo container standing in for Event Hubs): http://localhost:6501. Every event pushed to it shows up in `docker logs mesh-loom-analytics-sink`.

### Enterprise Systems services (Milestone 1)

Each has its own Swagger UI at `/swagger`; see [docs/architecture.md](docs/architecture.md) section 5 for the full endpoint list.

| Service | URL |
|---|---|
| Inventory.Api | http://localhost:5101 |
| Shipping.Api | http://localhost:5102 |
| LegacyErp.Adapter | http://localhost:5103 |
| FakePaymentGateway | http://localhost:5104 |
| FakeShippingCarrier | http://localhost:5105 |
| Orders.Api (Milestone 2) | http://localhost:5106 |
| Workers.Inventory (Milestone 3c; `/health` and `/health/ready` only) | http://localhost:5107 |
| Workers.Payment (Milestone 3d; `/health` and `/health/ready` only) | http://localhost:5108 |
| Workers.Shipping (Milestone 3d; `/health` and `/health/ready` only) | http://localhost:5109 |
| Workers.Notification (Milestone 3e; `/health` and `/health/ready` only) | http://localhost:5110 |

Orders.Api, Inventory.Api and Shipping.Api each connect to their own SQL Server database (`OrdersDb`, `InventoryDb`, `ShippingDb`) via their own least-privilege login, created by the one-shot `sql-init` job (`infra/sql-init/init-databases.sql`) from the passwords in `infra/.env`.

## Required secrets

No secret values are committed. Supply these yourself:

| Secret | Used by | docker compose | Local `dotnet run` (user-secrets) |
|---|---|---|---|
| `INTERNAL_API_KEY` / `InternalAuth:ApiKey` | Orders.Api, Inventory.Api, Shipping.Api, FakePaymentGateway, FakeShippingCarrier (validate it); Workers.Inventory, Workers.Payment, Workers.Shipping (send it) | `INTERNAL_API_KEY=` in `infra/.env` | `dotnet user-secrets set "InternalAuth:ApiKey" "<value>" --project services/<service>/src/<Project>`, same value in every service |
| `SEQ_ADMIN_PASSWORD` | Seq UI admin (http://localhost:8080) | `SEQ_ADMIN_PASSWORD=` in `infra/.env`; applied only on first run against an empty `seq-data` volume, and Seq asks for a new password at first login | not used |
| `MSSQL_SA_PASSWORD` | SQL Server `sa`: only the `sql-init` job and the Service Bus emulator's own database | `MSSQL_SA_PASSWORD=` in `infra/.env` | not used |
| `ORDERS_SVC_PASSWORD` / `ConnectionStrings:OrdersDb` | Orders.Api (`orders_svc` login) | `ORDERS_SVC_PASSWORD=` in `infra/.env`; compose builds the connection string | `dotnet user-secrets set "ConnectionStrings:OrdersDb" "Server=localhost,1433;Database=OrdersDb;User Id=orders_svc;Password=<value>;TrustServerCertificate=True" --project services/orders-api/src/Orders.Api` |
| `INVENTORY_SVC_PASSWORD` / `ConnectionStrings:InventoryDb` | Inventory.Api (`inventory_svc` login) | `INVENTORY_SVC_PASSWORD=` in `infra/.env` | `dotnet user-secrets set "ConnectionStrings:InventoryDb" "Server=localhost,1433;Database=InventoryDb;User Id=inventory_svc;Password=<value>;TrustServerCertificate=True" --project services/inventory-api/src/Inventory.Api` |
| `SHIPPING_SVC_PASSWORD` / `ConnectionStrings:ShippingDb` | Shipping.Api (`shipping_svc` login) | `SHIPPING_SVC_PASSWORD=` in `infra/.env` | `dotnet user-secrets set "ConnectionStrings:ShippingDb" "Server=localhost,1433;Database=ShippingDb;User Id=shipping_svc;Password=<value>;TrustServerCertificate=True" --project services/shipping-api/src/Shipping.Api` |

Compose refuses to start if any required value is missing (`infra/.env.example` lists them). Each API also fails fast at startup, naming the command above, if its connection string isn't configured. For a local `dotnet run`, the `<value>` passwords are the ones in your `infra/.env` (the compose SQL Server listens on `localhost:1433`). Values must not contain `'` or `;`.

`InternalAuth:ApiKey` is the shared key for service-to-service calls: the state-changing endpoints the Processing-layer workers call (`POST /v1/reservations`, `POST /v1/reservations/{id}/release`, `POST /v1/shipments`, `POST /v1/charges`, `POST /v1/charges/{id}/refund`, `POST /v1/carrier/shipments`, `PUT /v1/internal/orders/{id}/status`) require it in an `X-Internal-Api-Key` header and return `401` without it. Read endpoints such as `GET /v1/products` stay open. In each service's Swagger UI, **Authorize → InternalApiKey** sends the header on exactly those endpoints. See [docs/architecture.md](docs/architecture.md) sections 8 and 9.

## Repository layout

This repo uses one solution per service rather than a single root solution. Each service is intentionally isolated so it can be opened, built, and tested independently. The design split is:

- Domain: EF Core entities, business rules, and service-owned state.
- Contracts: DTOs used for public API boundaries and cross-service interoperability.
- Infrastructure: data access, persistence, and integration-specific plumbing.
- Api: the HTTP-facing entry point for a bounded context.

See [docs/architecture.md](docs/architecture.md) and [docs/coding-standards.md](docs/coding-standards.md) for the design rationale and repo conventions.
