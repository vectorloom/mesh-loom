# Architecture decision records

Why mesh-loom is built the way it is, one decision per file, in [MADR](https://adr.github.io/madr/) format: the problem, the options weighed, what was chosen and what it costs. Each record is written from the as-built sections of [architecture.md](../architecture.md), which stay the source of truth, and links the sections and commits that are its evidence. A decision that was later reversed keeps its record, marked **superseded**, next to the one that replaced it.

## Structure

- [0001](0001-one-solution-per-service.md) One solution per service, a private Domain, shared Contracts by project reference (not a NuGet feed).
- [0002](0002-shared-building-blocks.md) Shared building blocks for code no single service owns (five libraries, then Observability), and the fraud rule as plain code, not NRules.
- [0003](0003-ef-migrations-at-startup-locally.md) EF Core migrations at startup locally; a separate step in a real deployment.

## Messaging

- [0004](0004-service-bus-for-work-event-grid-for-notifications.md) Service Bus queues for work, an Event Grid namespace topic for notifications (pull needs a namespace; analytics to Event Hubs), with minimized payloads.
- [0005](0005-two-independent-outboxes.md) Two independent outboxes, MassTransit's and a hand-written Event Grid one, in one transaction.
- [0006](0006-idempotent-receivers.md) Idempotency at the receiving API, commands that carry their data, deterministic CommandIds.
- [0007](0007-native-dead-lettering-and-delayed-redelivery.md) Native dead-lettering, delayed redelivery, and when the `MessageDeadLettered` alert fires.

## Saga

- [0008](0008-worker-choreography.md) ~~Worker choreography~~ (Milestone 3). **Superseded by 0009.**
- [0009](0009-orchestration-over-messaging.md) The saga orchestrates the workers over messaging, not direct HTTP and not a MassTransit state machine.
- [0010](0010-durable-functions-on-azurite.md) Durable Functions (isolated, .NET 10) on Azurite; the Durable Task Scheduler not evaluated.
- [0011](0011-compensation-tombstones-and-command-ttl.md) Every compensation leaves a tombstone; forward commands expire with their step.
- [0012](0012-payment-token-just-in-time.md) The payment token fetched just in time, out of the saga's history, and finished history purged.

## Security and API

- [0013](0013-internal-api-key-and-the-bffs-own-client.md) A shared internal key for workers (managed identities in Azure); the Storefront as its own client-credentials client, never holding the key.
- [0014](0014-identity-locally-entra-external-id-in-azure.md) ASP.NET Core Identity for customers locally; Entra External ID in Azure.
- [0015](0015-secrets-only-in-env-and-user-secrets.md) Secrets only in `infra/.env` and user-secrets, no defaults, the committed ones replaced.
- [0016](0016-yarp-gateway-as-apim-stand-in.md) A YARP gateway as the stand-in for API Management: JWT at the edge, per-client limits, `/v1/internal` blocked, Orders.Api's port still published locally.
- [0017](0017-another-clients-order-is-404.md) Partner reads scoped to the creating client; another client's order is a 404, not a 403.
- [0018](0018-ownership-and-prices-left-to-the-storefront.md) ~~Ownership and prices left to the Storefront~~ (Milestone 5). **Superseded by 0017 and 0019.**
- [0019](0019-server-side-pricing.md) Orders.Api prices from Inventory.Api and refuses a changed price (409); the Storefront charges its checkout snapshot.
- [0020](0020-per-client-idempotency-key.md) An optional, per-client Idempotency-Key; refused requests aren't stored.

## Operational controls

- [0021](0021-fraud-check-flag-fails-closed.md) The fraud-check rule behind a feature flag, read per request, failing closed; Azure App Configuration in Azure.

## Observability

- [0022](0022-one-observability-building-block.md) One observability building block: OTLP through a collector locally, Azure Monitor in Azure, Seq as the trace store.
- [0023](0023-trace-context-across-async-hops.md) Trace context across async hops: the native `Diagnostic-Id`, and a `TraceParent` column on the Event Grid outbox.
- [0024](0024-public-edges-and-incoming-trace-context.md) Public edges (Storefront, gateway) accept a caller's `traceparent` only by configuration.

## Emulator fidelity (as tested, not as assumed)

- [0025](0025-service-bus-emulator-as-tested.md) The Service Bus emulator: send-only on queues (topics hang), scheduled-message cancel ignored, runtime queue creation unreliable, `mssql/server` instead of `azure-sql-edge`, the Durable app lease.
- [0026](0026-event-grid-emulator-as-tested.md) The Event Grid emulator: delivery count stuck at 1, no lock expiry, no dead-letter, in memory only, `traceparent` kept.

## Enterprise integration

- [0030](0030-erp-anti-corruption-layer.md) Completed orders reach the ERP through a fire-and-forget command after `Completed` and our own anti-corruption layer (`Workers.Erp`), not a saga step or an Event Grid subscriber.

## Data

- [0031](0031-retry-only-deadlocks.md) SQL Server deadlocks (1205) are retried by one shared EF Core execution strategy; connection errors and timeouts are not, since a write's commit outcome is unknown after them.

## Supply chain and build

- [0027](0027-pin-every-image-and-cdn-asset.md) Every image pinned as `tag@sha256` and every CDN asset with SRI, guarded by tests, kept current by Renovate's lockstep groups; the three incidents behind the rule.
- [0028](0028-no-transitive-pinning.md) No transitive pinning, and the shared-framework Pkcs lesson: check what actually loads.
- [0029](0029-ci-on-linux-and-warnings-as-errors.md) CI on Linux runs `build-all.sh`; warnings are errors, except the NuGet audit.
