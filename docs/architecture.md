# Sample Application Architecture — Layered API/Event-Driven Reference

This repository models an order-processing system built with a layered architecture: Experience -> Integration -> Processing -> Enterprise Systems, with cross-cutting observability and governance across all layers.

## 1. Layer map

- Experience: Storefront.Web
- Integration: Orders.Api, Service Bus, Event Grid
- Processing: workers and the Durable Functions orchestrator
- Enterprise Systems: Inventory.Api, Shipping.Api, LegacyErp.Adapter, FakePaymentGateway, FakeShippingCarrier
- Observability & Governance: Seq, Aspire Dashboard, health checks, structured logging, policies, and traceable event flow

## 2. Design principles

- One .NET solution per deployable service.
- Domain and contracts are intentionally separated. Domain models stay private to the owning service; contracts are reusable across service boundaries when needed.
- Shared common code lives under the BuildingBlocks solution rather than in a data-owning service.
- Local infrastructure runs in Docker so the services can be developed and tested in isolation without a cloud dependency.

## 3. Local messaging topology

The local infrastructure uses:

- SQL Server for transactional data.
- Service Bus emulator for durable work queues such as payment, inventory, shipping, and the order-placed trigger.
- Event Grid emulator for fan-out notifications and analytics subscribers.
- Seq and the .NET Aspire Dashboard for observability.

This is intentionally local-first and sample-focused: the host services are deliberately lightweight and are meant to evolve into real deployments over time.

## 4. Development notes

The repo is intentionally scaffolded to compile before real business logic is implemented. The goal at Milestone 0 is to establish the repo shape, solution boundaries, build pipeline, and infrastructure definitions so that later milestones can add behavior without reworking the architecture.

## 5. Enterprise Systems layer (Milestone 1)

All five services below are real (EF Core + SQL Server where noted, Serilog → Seq, Swagger/OpenAPI, health checks at `/health` and `/health/ready`, buildable via `docker compose up` with the repo root as build context). Every list/POST endpoint returns a `.Contracts` DTO — never a `.Domain` entity — per docs/coding-standards.md.

### Inventory.Api
Own database (`InventoryDb`, own `inventory_svc` SQL login). `Product` and `StockReservation`/`StockReservationLine` entities, each with a SQL Server `ROWVERSION` concurrency token. Seeded from `/seed-data/zava-diy-products.seed.json` on Development startup.

- `GET /v1/products` — paged (`skip`/`take`), returns `PagedResponse<ProductResponse>`.
- `GET /v1/products/{id}` — returns `ProductResponse`, 404 if missing.
- `POST /v1/reservations` — body `ReserveStockRequest` (OrderId + line items), returns `ReservationResult`. Idempotent by OrderId: a retried call — including a retried *failure* — replays the original outcome rather than re-checking current stock. 200 for `Reserved`, 422 for `InsufficientStock`, 409 (ProblemDetails) if a concurrent reservation raced the same product's stock.
- `POST /v1/reservations/{id}/release` — compensation endpoint; releasing an already-released reservation is a no-op. 409 on a genuine concurrent conflict.

### Shipping.Api
Own database (`ShippingDb`, own `shipping_svc` SQL login). `Shipment` entity with a `ROWVERSION` concurrency token.

- `POST /v1/shipments` — body `CreateShipmentRequest` (OrderId, RecipientName, Address), returns `ShipmentResponse`. Idempotent by OrderId.
- `GET /v1/shipments/{orderId}` — returns `ShipmentResponse`, 404 if missing.

### LegacyErp.Adapter
No database — deliberately no rich domain model (see docs/build-instructions.md). Persists received records to a local JSON-lines file (`data/legacy-order-records.jsonl`) rather than a real table.

- `POST /erp/SubmitOrderRecord` — body `SubmitOrderRecordRequest` (flat, old-style fields: `ORDR_ID`, `CUST_NM`, `TOT_AMT`, `ORDR_DT`, `STAT_CD`). Deliberately **not** under `/v1` — this endpoint models a legacy system's own wire format and routing, not ours, so it's exempt from the versioning convention that applies to the rest of the repo.

### FakePaymentGateway
No database — this process stands in for the external gateway itself, so its idempotency state is in-memory (`ConcurrentDictionary` keyed by `Idempotency-Key`), same tradeoff called out for LegacyErp.Adapter.

- `POST /v1/charges` — requires an `Idempotency-Key` header (Stripe's pattern); body `ChargeRequest`, returns `ChargeResult`. Declines deterministically above $5,000, plus a random ~5% decline rate (toggle: `PaymentGateway:RandomDeclinesEnabled`). Logs only a masked card token (last 4 characters) — never the full value.
- `POST /v1/charges/{id}/refund` — also requires `Idempotency-Key`; body `RefundRequest` (optional partial amount), returns `RefundResult`. 404 if the charge doesn't exist.

### FakeShippingCarrier
No database, same in-memory idempotency-by-header pattern as FakePaymentGateway.

- `POST /v1/carrier/shipments` — requires an `Idempotency-Key` header; body `CreateCarrierShipmentRequest`, returns `CarrierShipmentResult` (tracking number + estimated delivery date).
