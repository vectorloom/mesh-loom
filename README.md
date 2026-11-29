# mesh-loom

[![build](https://github.com/vectorloom/mesh-loom/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/vectorloom/mesh-loom/actions/workflows/build.yml)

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

- Seq UI: http://localhost:8080 (sign in as `admin` with `SEQ_ADMIN_PASSWORD`): every service's logs, and every trace's spans
- Seq ingestion: http://localhost:5341
- Aspire Dashboard: http://localhost:18888 (no sign-in locally): Traces, Structured logs, Metrics
- OpenTelemetry Collector, OTLP in: gRPC http://localhost:4317, HTTP http://localhost:4318. Every service sends its traces, metrics and logs here; the collector forwards them to the dashboard and the traces to Seq as well. For a `dotnet run` outside compose, set `OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317`. See [docs/architecture.md](docs/architecture.md) section 16
- Service Bus emulator connection string: `Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true`
- Event Grid emulator (namespace endpoint): http://localhost:6500. Orders.Api publishes CloudEvents to the namespace topic `order-events`, which has a pull (queue) subscription `notifications` and a push subscription to the analytics stand-in below (`infra/eventgrid-config/appsettings.json`). Use the `Azure.Messaging.EventGrid.Namespaces` clients with any `AzureKeyCredential`; the emulator ignores the key. It keeps events in memory only, so restarting it loses pending ones. See [docs/architecture.md](docs/architecture.md) sections 2 and 2b.
- Analytics sink (an HTTP echo container standing in for Event Hubs): http://localhost:6501. Every event pushed to it shows up in `docker logs mesh-loom-analytics-sink`.
- Azurite (the Durable Functions storage for the fulfillment saga): blobs, queues and tables on http://localhost:10000, 10001 and 10002, account `devstoreaccount1` with Azurite's well-known development key.

### Find an order's trace (Milestone 6)

One order is one trace, from the Storefront's checkout to its last status update, across every service it touches ([docs/architecture.md](docs/architecture.md) section 16).

- **From an OrderId** (the order page's address is `/orders/<OrderId>`): in Seq, search `OrderId = '<OrderId>'` for the order's log lines from every service, open one and copy its `@TraceId`. `@TraceId = '<TraceId>'` then lists every span and log line of the order. Open the same trace in the Aspire dashboard: **Traces**, filter by the TraceId, or go straight to http://localhost:18888/traces/detail/<TraceId> for the waterfall.
- **From a dead-lettered message:** its `Diagnostic-Id` application property is a W3C traceparent, `00-<TraceId>-<SpanId>-01`; the TraceId is the 32 hex digits after `00-`. Search Seq and open the dashboard with it as above. The message body has the OrderId too. The full runbook is in [docs/architecture.md](docs/architecture.md) section 10.

### The Storefront (Milestone 5)

Open http://localhost:5112, create an account, and shop. Payments use fake test tokens picked from a list (`pm_test_visa` and so on); FakePaymentGateway declines any order over 5000, and a new customer's first order over 1000 is held for review (approve it with `POST http://localhost:5106/v1/internal/orders/{id}/approve` and the internal key). The browser only ever talks to the Storefront; see [docs/architecture.md](docs/architecture.md) section 15.

### Placing orders as a partner (Milestone 6b)

`POST http://localhost:5106/v1/orders` with a client-credentials token (`POST /connect/token`, `grant_type=client_credentials`, client `partner-storefront` and `PARTNER_CLIENT_SECRET`). Three rules since Milestone 6b ([docs/architecture.md](docs/architecture.md) section 18):

- **Prices are checked.** Each line's `unitPrice` must be the product's current price in Inventory.Api, compared exactly (`10` and `10.00` match, `9.999` doesn't). Otherwise the order is refused with `409` and a `priceChanges` list (submitted and current price per line); an unknown product is a `422`; Inventory.Api unreachable is a `503`. Nothing is placed in any of these cases. At most 50 lines per order.
- **A client sees only its own orders.** `GET /v1/orders/{id}` and `GET /v1/orders?customerId=` return only orders the calling client placed; any other order is a `404`, as if it didn't exist.
- **`Idempotency-Key` header (optional).** 1 to 64 characters: letters, digits, `-`, `_`, `.` and `:`; case-sensitive; per client. Send the same key and body again (after a timeout, say) and you get the first response back, the same status, body and `Location`, with `Idempotent-Replayed: true`, instead of a second order. The same key with a different body is a `422`. A refused order (`400`, `409`, `422`, `503`) isn't stored, so fix the request and retry with the same key. Keys are remembered for 24 hours (`ORDERS_IDEMPOTENCY_KEY_LIFETIME`, below). The Storefront sends one per checkout attempt.

```bash
curl -i -X POST http://localhost:5106/v1/orders \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -H "Idempotency-Key: 6f1c5a54-1f1e-4d7a-9a52-1d5a0c1e2b3f" \
  -d '{"customerId":"c-1","items":[{"productId":"<id>","quantity":1,"unitPrice":<current price>}],"paymentMethodToken":"pm_test_visa","shipping":{"recipientName":"Ada","address":"1 Way"}}'
```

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
| OrderFulfillment.Orchestrator (Milestone 4; the Durable Functions saga: `/health`, `/health/ready` and the Durable status API) | http://localhost:5111 |
| **Storefront** (Milestone 5; the customer web app: register, browse, cart, checkout, order status) | **http://localhost:5112** |

Since Milestone 4 the Order Fulfillment saga owns every order's progress: it sends commands to the three workers' queues, waits for their replies, compensates on failure, and sets the order's status. Inspect a saga by its OrderId through the Durable status API (`/runtime/webhooks/durabletask/instances/<orderId>?showHistory=true`, which needs the host's system key; [docs/architecture.md](docs/architecture.md) sections 2c and 13 show how to read it). To demo a shipping failure, start FakeShippingCarrier with `SHIPPING_CARRIER_REJECT_ALL=true` (optional in `infra/.env`); `FULFILLMENT_STEP_TIMEOUT` and `FULFILLMENT_COMPENSATION_TIMEOUT` (default `00:10:00`) shorten the saga's reply timeouts. Finished sagas' history is purged hourly once older than `FULFILLMENT_HISTORY_RETENTION` (default 7 days). History recorded before Milestone 4b still contains payment tokens: let the purge remove it, or reset local state with `docker compose -f infra/docker-compose.yml down -v`.

Orders.Api, Inventory.Api and Shipping.Api each connect to their own SQL Server database (`OrdersDb`, `InventoryDb`, `ShippingDb`) via their own least-privilege login, created by the one-shot `sql-init` job (`infra/sql-init/init-databases.sql`) from the passwords in `infra/.env`.

## Required secrets

No secret values are committed. Supply these yourself:

| Secret | Used by | docker compose | Local `dotnet run` (user-secrets) |
|---|---|---|---|
| `INTERNAL_API_KEY` / `InternalAuth:ApiKey` | Orders.Api, Inventory.Api, Shipping.Api, FakePaymentGateway, FakeShippingCarrier (validate it); Workers.Inventory, Workers.Payment, Workers.Shipping, OrderFulfillment.Orchestrator (send it) | `INTERNAL_API_KEY=` in `infra/.env` | `dotnet user-secrets set "InternalAuth:ApiKey" "<value>" --project services/<service>/src/<Project>`, same value in every service |
| `SEQ_ADMIN_PASSWORD` | Seq UI admin (http://localhost:8080) | `SEQ_ADMIN_PASSWORD=` in `infra/.env`; compose hands it to Seq as a first-run password hash, so `admin` signs in with it directly, with no password change asked. It applies only on the first run against an empty `seq-data` volume: an existing volume keeps the password it has (`docker compose down -v` resets it, along with all other local data) | not used |
| `MSSQL_SA_PASSWORD` | SQL Server `sa`: only the `sql-init` job and the Service Bus emulator's own database | `MSSQL_SA_PASSWORD=` in `infra/.env` | not used |
| `ORDERS_SVC_PASSWORD` / `ConnectionStrings:OrdersDb` | Orders.Api (`orders_svc` login) | `ORDERS_SVC_PASSWORD=` in `infra/.env`; compose builds the connection string | `dotnet user-secrets set "ConnectionStrings:OrdersDb" "Server=localhost,1433;Database=OrdersDb;User Id=orders_svc;Password=<value>;TrustServerCertificate=True" --project services/orders-api/src/Orders.Api` |
| `INVENTORY_SVC_PASSWORD` / `ConnectionStrings:InventoryDb` | Inventory.Api (`inventory_svc` login) | `INVENTORY_SVC_PASSWORD=` in `infra/.env` | `dotnet user-secrets set "ConnectionStrings:InventoryDb" "Server=localhost,1433;Database=InventoryDb;User Id=inventory_svc;Password=<value>;TrustServerCertificate=True" --project services/inventory-api/src/Inventory.Api` |
| `SHIPPING_SVC_PASSWORD` / `ConnectionStrings:ShippingDb` | Shipping.Api (`shipping_svc` login) | `SHIPPING_SVC_PASSWORD=` in `infra/.env` | `dotnet user-secrets set "ConnectionStrings:ShippingDb" "Server=localhost,1433;Database=ShippingDb;User Id=shipping_svc;Password=<value>;TrustServerCertificate=True" --project services/shipping-api/src/Shipping.Api` |
| `STOREFRONT_SVC_PASSWORD` / `ConnectionStrings:StorefrontIdentity` | Storefront.Web (`storefront_svc` login, its `StorefrontIdentity` customer-account database) | `STOREFRONT_SVC_PASSWORD=` in `infra/.env` | `dotnet user-secrets set "ConnectionStrings:StorefrontIdentity" "Server=localhost,1433;Database=StorefrontIdentity;User Id=storefront_svc;Password=<value>;TrustServerCertificate=True" --project services/storefront-web/src/Storefront.Web` |
| `ORDERS_PARTNER_SIGNING_KEY` / `PartnerAuth:SigningKey` | Orders.Api: signs (and validates) its client-credentials tokens; at least 32 characters | `ORDERS_PARTNER_SIGNING_KEY=` in `infra/.env` | `dotnet user-secrets set "PartnerAuth:SigningKey" "<value>" --project services/orders-api/src/Orders.Api` |
| `PARTNER_CLIENT_SECRET` / `PartnerAuth:Clients:partner-storefront` | Orders.Api's B2B partner client `partner-storefront` (the E2E tests and the manual checks use it) | `PARTNER_CLIENT_SECRET=` in `infra/.env` | `dotnet user-secrets set "PartnerAuth:Clients:partner-storefront" "<value>" --project services/orders-api/src/Orders.Api` |
| `STOREFRONT_CLIENT_SECRET` / `PartnerAuth:Clients:storefront-web`, `OrdersApi:ClientSecret` | Orders.Api (validates it) and the Storefront (sends it), the Storefront's own client `storefront-web` | `STOREFRONT_CLIENT_SECRET=` in `infra/.env` | `dotnet user-secrets set "PartnerAuth:Clients:storefront-web" "<value>" --project services/orders-api/src/Orders.Api`, and the same value with `dotnet user-secrets set "OrdersApi:ClientSecret" "<value>" --project services/storefront-web/src/Storefront.Web` |

Optional, with a default (Milestone 6b): `ORDERS_IDEMPOTENCY_KEY_LIFETIME` in `infra/.env` (`Idempotency:KeyLifetime` for a `dotnet run`), how long Orders.Api remembers an `Idempotency-Key`, default `1.00:00:00` (24 h). Milestone 6b adds no new secret: the second partner client its tests use is the existing `partner-storefront`.

Compose refuses to start if any required value is missing (`infra/.env.example` lists them). Each API also fails fast at startup, naming the command above, if its connection string isn't configured; Orders.Api does the same without a signing key (or one shorter than 32 characters) or without a client. Generate the key and secrets with `openssl rand -hex 32`. For a local `dotnet run`, the `<value>` passwords are the ones in your `infra/.env` (the compose SQL Server listens on `localhost:1433`). Values must not contain `'` or `;`.

`InternalAuth:ApiKey` is the shared key for service-to-service calls: the endpoints the Processing-layer workers and the saga call (`POST /v1/reservations`, `GET /v1/reservations?orderId=`, `POST /v1/reservations/{id}/release`, `POST /v1/shipments`, `POST /v1/charges`, `GET /v1/charges?orderId=`, `POST /v1/charges/{id}/refund`, `POST /v1/carrier/shipments`, `PUT /v1/internal/orders/{id}/status`), and the review endpoints that release a flagged order (`POST /v1/internal/orders/{id}/approve` and `/reject`), require it in an `X-Internal-Api-Key` header and return `401` without it. Read endpoints such as `GET /v1/products` stay open. In each service's Swagger UI, **Authorize → InternalApiKey** sends the header on exactly those endpoints. See [docs/architecture.md](docs/architecture.md) sections 8 and 9.

## Build and test

```bash
./build-all.sh                      # builds and tests every services/*/*.slnx (Docker needed for the Testcontainers tests)
MESHLOOM_E2E=1 ./build-all.sh       # also runs the end-to-end tests against the running compose stack
```

CI ([.github/workflows/build.yml](.github/workflows/build.yml)) runs `./build-all.sh` on Linux for every push to `main` and every pull request: the unit and Testcontainers tests, with no secrets. The E2E suites run locally only (`MESHLOOM_E2E=1`), because they need the whole compose stack running, with the secrets in `infra/.env`, and they stop and recreate its containers; in CI they report as skipped.

The end-to-end tests (category `E2E`) place real orders through the compose stack and check that the fulfillment saga completes a normal order and compensates a declined one. Since Milestone 4b they also prove a stale command can't act on a compensated order: those tests stop and start workers and recreate the orchestrator with short timeouts (restoring it afterwards), so run them against a stack nothing else is using. They read the internal key from `infra/.env` (or `MESHLOOM_E2E_INTERNAL_API_KEY`). See [docs/architecture.md](docs/architecture.md) section 10.

Since Milestone 5 a second suite, `StorefrontEndToEndTests`, drives the Storefront (http://localhost:5112) like a browser: register, browse, buy (the order completes with a tracking number), an order over 5000 that is compensated, and a new customer's first order over 1000 held for review. Since Milestone 6b it also checks the hardened partner API: the same `Idempotency-Key` twice is one order, a double-clicked checkout is one order, a tampered price is a `409`, and another client can't read the Storefront's order. It reads two values from `infra/.env`: `SEQ_ADMIN_PASSWORD` (the trace check, Milestone 6) and `PARTNER_CLIENT_SECRET` (to call Orders.Api as the partner).

Only one E2E run drives the stack at a time: every E2E suite holds an exclusive lock on `tmp/e2e.lock`, and a second run waits up to `MESHLOOM_E2E_LOCK_TIMEOUT` (default 10 minutes) before failing with a message naming the file. `build-all.sh` runs each `dotnet test` with a hang timeout and a mini dump (`MESHLOOM_TEST_HANG_TIMEOUT`, default `10m`) and each solution's tests under an overall timeout (`MESHLOOM_TEST_SOLUTION_TIMEOUT`, default `20m`), writes results to `TestResults/`, and ends with a per-solution summary; its exit code is non-zero if anything failed. See [docs/architecture.md](docs/architecture.md) section 15.

## Repository layout

This repo uses one solution per service rather than a single root solution. Each service is intentionally isolated so it can be opened, built, and tested independently. The design split is:

- Domain: EF Core entities, business rules, and service-owned state.
- Contracts: DTOs used for public API boundaries and cross-service interoperability.
- Infrastructure: data access, persistence, and integration-specific plumbing.
- Api: the HTTP-facing entry point for a bounded context.

See [docs/architecture.md](docs/architecture.md) and [docs/coding-standards.md](docs/coding-standards.md) for the design rationale and repo conventions.
