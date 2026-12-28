# mesh-loom

[![build](https://github.com/vectorloom/mesh-loom/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/vectorloom/mesh-loom/actions/workflows/build.yml)

A layered, event-driven order-processing system in .NET 10, built to show how the pieces of an Azure integration architecture fit together, and what each one costs, with every Azure service replaced by an emulator or a stand-in so the whole thing runs in `docker compose`. A customer checks out; the order is priced, checked for fraud, reserved, charged, shipped and completed (or compensated), and every step is one trace you can open. The product catalog is 88 products from Microsoft's [Zava DIY sample dataset](https://github.com/microsoft/ai-tour-26-zava-diy-dataset-plus-mcp), used under the MIT License ([notice](seed-data/NOTICE-ZAVA.md)); mesh-loom isn't a Microsoft project.

## What it demonstrates

| Layer | Built with | Azure equivalent |
|---|---|---|
| **Experience** | Storefront: ASP.NET Core MVC + Vue 3 as a backend-for-frontend, ASP.NET Core Identity | App Service, Entra External ID |
| **Edge** | YARP gateway: JWT validation, per-client rate limits, `/v1/internal` blocked | API Management |
| **Integration** | Orders.Api (MediatR, FluentValidation, client-credentials OAuth, Idempotency-Key, two transactional outboxes) | App Service / Container Apps |
| **Messaging** | Service Bus queues for work (MassTransit 8), an Event Grid namespace topic for notifications | Service Bus, Event Grid, Event Hubs |
| **Orchestration** | Order Fulfillment saga on Durable Functions: commands to workers, replies, timeouts, compensation with tombstones | Azure Functions + Durable |
| **Processing** | Five workers (inventory, payment, shipping, notification, and the ERP's anti-corruption layer); the fraud rule behind a fail-closed feature flag | Container Apps, App Configuration |
| **Enterprise systems** | Inventory.Api and Shipping.Api (each with its own SQL Server database), a legacy ERP adapter that every completed order reaches through the saga and an anti-corruption layer, a fake payment gateway and carrier | Azure SQL, third-party APIs |
| **Observability** | OpenTelemetry + Serilog in one building block; one order is one trace across all 14 hosts | Azure Monitor / Application Insights |

![One order's trace in the Aspire dashboard](docs/images/order-trace.png)

One order, one trace: the checkout, the gateway, Orders.Api, the saga, every worker and API, down to the last status update and the ERP submission. The dashboard counts 15 resources for the 14 hosts because the saga reports as two: the Functions host and its worker process.

**Not in this repo (yet):** an Azure deployment (every Azure service above is an emulator or a local stand-in) and CI for the end-to-end tests (they run locally only). The full open list is in [docs/architecture.md](docs/architecture.md) §12.

The **why** behind each choice, with the options that lost, is in the [decision records](docs/adr/README.md). What was actually built and tested, milestone by milestone, is in [docs/architecture.md](docs/architecture.md), the source of truth.

## Layout

```
services/<service>/            one solution per deployable service (14), each with src/ and tests/
  orders-api/                  Orders.Domain (private) / .Contracts (shared) / .Infrastructure / .Api
  api-gateway/                 the YARP edge
  order-fulfillment-orchestrator/  the Durable Functions saga
  workers-*/, inventory-api/, shipping-api/, storefront-web/, fake-*/, legacy-erp-adapter/
  shared-building-blocks/      event bus, messaging and worker plumbing, service auth, observability, rules
infra/                         docker-compose.yml, emulator configs, the OpenTelemetry Collector
docs/                          architecture.md, adr/, coding-standards.md, local-development.md
seed-data/                     the Zava DIY product catalog and its license notice
build-all.sh                   builds and tests every solution
```

## Run it

You need Docker and the .NET 10 SDK (`global.json`). Give Docker at least **4 GB** of memory: the idle stack is 23 containers (it used about 1.4 GB, measured with `docker stats`, before the ERP worker was added), and the full test run, Testcontainers included, ran in a Docker VM with 4 GB. The first `--build` pulls every base image and builds 14 service images, so expect several minutes.

```bash
cp infra/.env.example infra/.env      # fill in every required value; the file explains each
docker compose -f infra/docker-compose.yml up -d --build
```

Generate keys and client secrets with `openssl rand -hex 32`, but **not the SQL passwords**: SQL Server needs three of uppercase, lowercase, digits and symbols, and won't start with a hex-only `MSSQL_SA_PASSWORD`. Use `echo "$(openssl rand -base64 24)Aa1_"` for each `*_PASSWORD`. Compose refuses to start with a value missing, and nothing secret is committed.

| Open | URL |
|---|---|
| **Storefront**: register, shop, watch the order progress | http://localhost:5112 |
| **API gateway**: the partner API (`/connect/token`, `/v1/orders`) | http://localhost:5100 |
| **Aspire dashboard**: traces, logs, metrics | http://localhost:18888 |
| **Seq**: logs and spans, searchable (`admin` / `SEQ_ADMIN_PASSWORD`) | http://localhost:8080 |
| Orders.Api Swagger (published locally only; in Azure it sits behind APIM) | http://localhost:5106/swagger |

Try a first-time order over 1000 (held for review), an order over 5000 (declined, compensated), and anything else (completed with a tracking number). Every other endpoint, the secrets for running one service with `dotnet run`, the partner API's rules and the demo switches are in [docs/local-development.md](docs/local-development.md).

## Build and test

```bash
./build-all.sh                    # every solution's unit and Testcontainers tests (needs Docker)
MESHLOOM_E2E=1 ./build-all.sh     # also the end-to-end suites, against the running compose stack
```

The script ends with a per-solution pass/fail table. Warnings are errors in every project.

**CI and Renovate.** GitHub Actions runs `./build-all.sh` on a pinned Linux runner for every push to `main` and every pull request, with no secrets; the E2E suites run locally only, since they need the stack. Renovate opens one monthly pull request for patch and digest updates and one per minor, with lockstep groups where versions must move together. Every container image is pinned as `tag@sha256` and guarded by tests ([ADR 0027](docs/adr/0027-pin-every-image-and-cdn-asset.md)).

## Read next

- [docs/adr/README.md](docs/adr/README.md): the decision records, by theme.
- [docs/architecture.md](docs/architecture.md): the layer mapping (§1), the emulator findings (§2a-2d), and each milestone as built (§6-21).
- [docs/coding-standards.md](docs/coding-standards.md): the rules every service follows.
