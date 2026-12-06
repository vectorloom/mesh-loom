# Local development reference

The details the [README](../README.md) leaves out: every local endpoint, every secret and how to supply it outside compose, the partner API's rules, and the knobs for demos. The design behind them is in [architecture.md](architecture.md) and the [decision records](adr/README.md).

## Endpoints

| What | URL | Notes |
|---|---|---|
| **API gateway** (Milestone 7) | http://localhost:5100 | The public edge for Orders.Api's partner routes (`/connect/token`, `/v1/orders`, `/v1/orders/{id}`). Validates the token, rate-limits per client, `404` for `/v1/internal/*`. [architecture.md](architecture.md) §19 |
| **Storefront** | http://localhost:5112 | Register, browse, cart, checkout, order status. Calls Orders.Api through the gateway |
| Inventory.Api | http://localhost:5101 | `/swagger` |
| Shipping.Api | http://localhost:5102 | `/swagger` |
| LegacyErp.Adapter | http://localhost:5103 | `/swagger`. Since Milestone 7b both endpoints need the internal key; `GET /erp/OrderRecords/<OrderId>` shows what the ERP holds for an order |
| FakePaymentGateway | http://localhost:5104 | `/swagger`; declines any amount over 5000 |
| FakeShippingCarrier | http://localhost:5105 | `/swagger` |
| Orders.Api | http://localhost:5106 | `/swagger`. Published locally for tests, E2E and Swagger; in Azure only API Management would be public |
| Workers.Inventory, .Payment, .Shipping, .Notification | http://localhost:5107 to 5110 | `/health` and `/health/ready` only |
| Workers.Erp | http://localhost:5113 | Milestone 7b, the ERP's anti-corruption layer: `/health` and `/health/ready` only |
| OrderFulfillment.Orchestrator | http://localhost:5111 | The Durable Functions saga: health and the Durable status API |
| Seq | http://localhost:8080 | Sign in as `admin` with `SEQ_ADMIN_PASSWORD`: every service's logs and every trace's spans |
| Aspire dashboard | http://localhost:18888 | No sign-in locally: Traces, Structured logs, Metrics |
| OpenTelemetry Collector | gRPC http://localhost:4317, HTTP http://localhost:4318 | For a `dotnet run` outside compose: `OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317` |
| Service Bus emulator | `Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true` | Queues only ([ADR 0025](adr/0025-service-bus-emulator-as-tested.md)), declared in `infra/servicebus-config/Config.json` and read **only at startup**: after a change (Milestone 7b added `erp-queue`), restart it, `docker compose -f infra/docker-compose.yml restart servicebus-emulator`, or the new queue doesn't exist |
| Event Grid emulator | http://localhost:6500 | Namespace topic `order-events`; any `AzureKeyCredential`; in memory only ([ADR 0026](adr/0026-event-grid-emulator-as-tested.md)) |
| Analytics sink | http://localhost:6501 | Stands in for Event Hubs; `docker logs mesh-loom-analytics-sink` |
| Azurite | http://localhost:10000-10002 | The saga's task hub; account `devstoreaccount1` |

## Required secrets

No secret values are committed. Compose reads them from `infra/.env` (copy `infra/.env.example`, which explains each) and refuses to start without one; every service fails fast at startup, naming the fix, if its own is missing. Generate keys and client secrets with `openssl rand -hex 32`. **SQL passwords need more:** SQL Server's policy wants three of uppercase, lowercase, digits and symbols, and a hex-only `MSSQL_SA_PASSWORD` stops SQL Server from starting (checked on the pinned image), so generate each `*_PASSWORD` with `echo "$(openssl rand -base64 24)Aa1_"`. Values must not contain `'` or `;`.

For a local `dotnet run` of one service, set its values with user-secrets (`--project services/<service>/src/<Project>`); the SQL passwords are the ones in your `infra/.env` (the compose SQL Server listens on `localhost:1433`).

| `infra/.env` | Used by | user-secrets for `dotnet run` |
|---|---|---|
| `INTERNAL_API_KEY` | Orders.Api, Inventory.Api, Shipping.Api, FakePaymentGateway, FakeShippingCarrier and (Milestone 7b) LegacyErp.Adapter validate it; the workers and the orchestrator send it | `InternalAuth:ApiKey`, the same value in every service |
| `SEQ_ADMIN_PASSWORD` | Seq's `admin`, applied as a first-run hash on an empty `seq-data` volume only | not used |
| `MSSQL_SA_PASSWORD` | SQL Server `sa`: the `sql-init` job and the Service Bus emulator's database | not used |
| `ORDERS_SVC_PASSWORD` | Orders.Api (`orders_svc`) | `ConnectionStrings:OrdersDb` = `Server=localhost,1433;Database=OrdersDb;User Id=orders_svc;Password=<value>;TrustServerCertificate=True` |
| `INVENTORY_SVC_PASSWORD` | Inventory.Api (`inventory_svc`) | `ConnectionStrings:InventoryDb`, same shape |
| `SHIPPING_SVC_PASSWORD` | Shipping.Api (`shipping_svc`) | `ConnectionStrings:ShippingDb`, same shape |
| `STOREFRONT_SVC_PASSWORD` | the Storefront's `StorefrontIdentity` database (`storefront_svc`) | `ConnectionStrings:StorefrontIdentity`, same shape |
| `ORDERS_PARTNER_SIGNING_KEY` | Orders.Api signs its client-credentials tokens with it (at least 32 characters); the gateway validates them with it | `PartnerAuth:SigningKey` in Orders.Api **and** the gateway (`services/api-gateway/src/Gateway`) |
| `PARTNER_CLIENT_SECRET` | the B2B partner client `partner-storefront` (the E2E tests and manual checks use it) | `PartnerAuth:Clients:partner-storefront` in Orders.Api |
| `STOREFRONT_CLIENT_SECRET` | the Storefront's own client `storefront-web` | `PartnerAuth:Clients:storefront-web` in Orders.Api, and `OrdersApi:ClientSecret` in the Storefront |

The SQL logins are created once, when the SQL Server volume is first initialized. After changing a database password, recreate the volumes (this deletes all local data): `docker compose -f infra/docker-compose.yml down -v`.

**Optional settings** (`infra/.env`, all with defaults): `ORDERS_IDEMPOTENCY_KEY_LIFETIME` (24 h), `ORDERS_FRAUD_CHECK` (`true`; `false` turns the fraud-check rule off, only an explicit false does, [ADR 0021](adr/0021-fraud-check-flag-fails-closed.md)), `SHIPPING_CARRIER_REJECT_ALL` (`false`; `true` makes every carrier booking fail, to demo compensation), `FULFILLMENT_STEP_TIMEOUT` and `FULFILLMENT_COMPENSATION_TIMEOUT` (10 minutes, with per-step overrides), `FULFILLMENT_HISTORY_RETENTION` (7 days). Apply one with `docker compose -f infra/docker-compose.yml up -d <service>`.

## The internal key

The endpoints the Processing-layer workers and the saga call require `X-Internal-Api-Key` and return `401` without it: `POST /v1/reservations` (and its release and lookup), `POST /v1/shipments` (and cancel, carrier details), `POST /v1/charges` (and refund, lookup), `POST /v1/carrier/shipments`, LegacyErp.Adapter's `POST /erp/SubmitOrderRecord` and `GET /erp/OrderRecords/{ORDR_ID}` (Milestone 7b), and Orders.Api's `/v1/internal/orders/{id}/status`, `/payment-method`, `/approve` and `/reject`. Read endpoints such as `GET /v1/products` stay open. In each Swagger UI, **Authorize → InternalApiKey** sends it on exactly those endpoints. Through the gateway, `/v1/internal/*` is always a `404`, key or not.

## Placing orders as a partner

Through the gateway (or Orders.Api directly on 5106, which enforces the same rules):

```bash
TOKEN=$(curl -s -X POST http://localhost:5100/connect/token \
  -d grant_type=client_credentials -d client_id=partner-storefront -d client_secret="$PARTNER_CLIENT_SECRET" | jq -r .access_token)

curl -i -X POST http://localhost:5100/v1/orders \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -H "Idempotency-Key: 6f1c5a54-1f1e-4d7a-9a52-1d5a0c1e2b3f" \
  -d '{"customerId":"c-1","items":[{"productId":"<id>","quantity":1,"unitPrice":<current price>}],"paymentMethodToken":"pm_test_visa","shipping":{"recipientName":"Ada","address":"1 Way"}}'
```

- **Prices are checked** against Inventory.Api, exactly (`10` and `10.00` match, `9.999` doesn't): otherwise `409` with a `priceChanges` list; an unknown product is a `422`; Inventory.Api unreachable a `503`. At most 50 lines. ([ADR 0019](adr/0019-server-side-pricing.md))
- **A client sees only its own orders**; any other is a `404`. ([ADR 0017](adr/0017-another-clients-order-is-404.md))
- **`Idempotency-Key`** (optional, 1-64 of letters, digits, `-_.:`, case-sensitive, per client): the same key and body replay the first response with `Idempotent-Replayed: true`; a different body is a `422`; refusals aren't stored; keys last 24 h. ([ADR 0020](adr/0020-per-client-idempotency-key.md))
- **Through the gateway**: no or a bad token is a `401` at the edge; each client has its own rate limit (a `429` with `Retry-After`); the `201`'s `Location` is relative, so it resolves to the gateway. ([ADR 0016](adr/0016-yarp-gateway-as-apim-stand-in.md))

A new customer's first order over 1000 is held as `PendingReview`; release it with `POST http://localhost:5106/v1/internal/orders/{id}/approve` and the internal key.

## The saga

The Order Fulfillment saga owns every order's progress after it is placed: it sends commands to the workers' queues, waits for replies, compensates on failure and sets the status. Inspect one by its OrderId through the Durable status API (`http://localhost:5111/runtime/webhooks/durabletask/instances/<orderId>?showHistory=true&code=<system key>`; [architecture.md](architecture.md) §2c shows how to read the key from the container).

## Find an order's trace

One order is one trace, from the Storefront's checkout through the gateway, Orders.Api, the saga and every worker to its last status update.

- **From an OrderId** (the order page is `/orders/<OrderId>`): in Seq, `OrderId = '<OrderId>'`, open a line and copy its `@TraceId`; `@TraceId = '<TraceId>'` lists every span and log line. In the dashboard: http://localhost:18888/traces/detail/<TraceId>.
- **From a dead-lettered message**: its `Diagnostic-Id` application property is `00-<TraceId>-<SpanId>-01`. The DLQ runbook is in [architecture.md](architecture.md) §10.

## Tests

`./build-all.sh` builds and tests every `services/*/*.slnx` except the E2E category; `MESHLOOM_E2E=1 ./build-all.sh` adds the E2E suites against the running stack. The E2E tests place real orders, stop and start workers and recreate the orchestrator (restoring it afterwards), so run them on a stack nothing else is using. They read `INTERNAL_API_KEY`, `PARTNER_CLIENT_SECRET`, `STOREFRONT_CLIENT_SECRET`, `ORDERS_PARTNER_SIGNING_KEY` (the trace secret scan) and `SEQ_ADMIN_PASSWORD` from `infra/.env` (or `MESHLOOM_E2E_<NAME>`). Only one E2E run drives the stack at a time (a lock on `tmp/e2e.lock`, waiting up to `MESHLOOM_E2E_LOCK_TIMEOUT`). Every test run has a hang timeout (`MESHLOOM_TEST_HANG_TIMEOUT`, default `10m`) and each solution an overall one (`MESHLOOM_TEST_SOLUTION_TIMEOUT`, `20m`); results go to `TestResults/`, with a per-solution summary.
