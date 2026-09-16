# Coding & Architecture Standards

## API & error handling

- Every error response uses RFC 7807 `ProblemDetails` (`services.AddProblemDetails()` plus a global exception-handling middleware/filter) — no bare 500s or raw stack traces leaking to callers.
- Consistent status codes: 200/201/204 for success, 400 for request/validation errors, 404 for not found, 409 for conflicts, 422 for business-rule violations (e.g. insufficient stock), 500 reserved for genuinely unexpected failures.
- API versioning via `Asp.Versioning.Http`, routes prefixed `/v1/...`, from the first endpoint written.
- FluentValidation validates every inbound command/request DTO (from the relevant `.Contracts` project) at the boundary, before any domain or business logic runs.
- Every service exposes `/health` (liveness) and `/health/ready` (readiness — actually checks its DB and Service Bus connectivity) via `Microsoft.Extensions.Diagnostics.HealthChecks`; wire these into docker-compose `healthcheck:` blocks so `docker compose ps` shows real health, not just "running."
- An API endpoint's method signature returns a `.Contracts` DTO, never a `.Domain` entity — mapping happens explicitly in the `.Api` project (a small mapper class or extension methods is enough; AutoMapper is optional, not required).

## Automated testing

- A milestone that only says "confirm manually" isn't done — every milestone that adds logic adds automated tests for that logic in the same milestone. Use xUnit throughout.
- Full bounded-context services (Orders/Inventory/Shipping) split tests by layer: `<X>.Domain.Tests` for fast unit tests with no external dependencies (entities, domain logic), `<X>.Api.Tests` for integration tests (`WebApplicationFactory<Program>` + **Testcontainers** for SQL Server and the Service Bus emulator). Thinner services use a single `<X>.Tests` project.
- Unit tests cover MediatR handlers, FluentValidation validators, and the business-rule/fraud-check logic in isolation.
- The saga's compensation path (Milestone 4) gets an automated integration test, not just a manual "force a decline and eyeball it" check: assert that a forced payment decline results in the inventory reservation being released and the order ending in `Failed`/`Compensated`.
- Every idempotent endpoint (per "Data consistency & resilience" above) gets a test that calls it twice with the same key and asserts no duplicate was created. Every entity with a concurrency token gets a test that two conflicting updates produce a `409 Conflict`, not a lost update.
- `build-all.sh` should grow a `dotnet test` pass alongside its `dotnet build` pass once the first test project exists.

## Security hardening

- No secrets (connection strings, passwords, keys) are ever committed. Use .NET user-secrets per project locally, and a gitignored `.env` file for docker-compose container secrets; the README documents which secrets are required, without values.
- `UseHttpsRedirection()` and dev certs enforced on every service; docs/architecture.md notes that a real Azure deployment would terminate TLS at the gateway instead.
- EF Core only — no raw or concatenated SQL anywhere, closing off injection by construction. Validate and cap payload sizes on every POST endpoint.
- Service-to-service calls between the Enterprise Systems APIs and the Processing-layer workers/saga are not left wide open even locally: protect them with a shared local API key or client-credentials token validated via middleware (separate from the partner-facing OAuth flow on Orders.Api), noting that a real Azure deployment would replace this with managed identities.

## Data consistency & resilience (event-driven correctness)

- **Transactional outbox, not a bare dual write.** Any handler that both writes to its own database and publishes an integration event does so as one atomic unit — this is **not** a "your call" choice; it's mandatory wherever it applies. Publish-after-save as two independent operations is the well-known "dual write" bug: a crash between them either loses the event or publishes one for an order that was never actually persisted. Orders.Api's `OrderPlaced` event has two independent destinations (Service Bus for the saga trigger and command queues, Event Grid for the notifications/analytics fan-out — see docs/architecture.md section 2), so it uses two independently-scoped outbox mechanisms in the same database transaction: MassTransit's EF Core transactional outbox (`AddEntityFrameworkOutbox`) for the Service Bus leg, and a small hand-rolled EF Core outbox table + dispatcher for the Event Grid leg (built on the official Azure.Messaging.EventGrid SDK, since MassTransit doesn't have a first-class Event Grid transport). Each is simple and well-understood on its own; stretching one mechanism to cover a transport it wasn't built for would be the actual anti-pattern.
- **Idempotent consumers.** Service Bus, like virtually every message broker, is at-least-once delivery — every consumer will eventually see a duplicate (a redelivery after a crash before the lock renews, a retry after a transient failure). Every state-changing Enterprise Systems endpoint the workers/saga call (`POST /v1/reservations`, `POST /v1/charges`, `POST /v1/shipments`, `POST /v1/carrier/shipments`) is idempotent, keyed by OrderId or an explicit `Idempotency-Key` header — the same pattern Stripe uses in real life, fittingly, since `FakePaymentGateway` stands in for exactly that kind of API. Calling it twice with the same key returns the existing result rather than creating a duplicate.
- **Dead-letter awareness.** Every queue/subscription sets an explicit `MaxDeliveryCount`; a message that exceeds it dead-letters automatically rather than looping forever, and the worker that last handled it logs a distinct, alertable event when that happens. Automated DLQ reprocessing tooling is out of scope for the sample, but the operational runbook (inspect the DLQ via the Service Bus emulator's admin tooling, decide resubmit vs. discard) is documented in docs/architecture.md.
- **Optimistic concurrency.** `Order`, `Product`/`StockReservation`, and `Shipment` each carry a concurrency token (EF Core `[Timestamp]`/`IsRowVersion()`); a conflicting concurrent update throws `DbUpdateConcurrencyException`, which the Api layer maps to `409 Conflict` (ProblemDetails), never a bare 500.
- **Resilience beyond retry.** Every outbound `HttpClient` gets an explicit timeout policy alongside its Polly retry/circuit-breaker — a retry loop with no timeout can still hang indefinitely on a stuck call.
- **Event schema versioning.** Integration events (`OrderPlaced`, etc.) only change additively (new optional fields); a breaking change ships as a new event type (`OrderPlacedV2`) rather than mutating the existing contract in place, so existing subscribers don't silently break.
- **Graceful shutdown.** Worker `BackgroundService`s respect the host's shutdown `CancellationToken` and let an in-flight message finish (or explicitly abandon its lock) instead of being killed mid-processing.
- **Database per service, for real.** All data-owning services share one SQL Server *container* locally for convenience, but never one *database* — each connects to its own database (`OrdersDb`, `InventoryDb`, `ShippingDb`, ...) using its own least-privilege SQL login, never the `sa` account, and no service's code ever queries another service's database directly. docs/architecture.md notes a real deployment would likely use separate Azure SQL databases, or separate servers, per service.
- **Migration strategy.** Development applies pending migrations automatically at startup (`dbContext.Database.MigrateAsync()`) for convenience; docs/architecture.md notes a real deployment would instead run migrations as a separate one-off step (an EF Core migration bundle or an init job) before rolling out new instances, to avoid multiple scaled-out replicas racing to apply the same migration concurrently.

## Multi-project repo hygiene

- A root `Directory.Build.props` centralizes the MSBuild properties every one of the ~35 projects would otherwise repeat (`TargetFramework net10.0`, `Nullable enable`, `ImplicitUsings enable`, `LangVersion latest`) — not restated per-project.
- A root `Directory.Packages.props` turns on [Central Package Management](https://learn.microsoft.com/nuget/consume-packages/central-package-management) (`ManagePackageVersionsCentrally=true`), so every `PackageReference` across every project is version-pinned in exactly one place instead of 35 places silently drifting.
- A root `.editorconfig` sets baseline .NET code-style conventions (naming, `var` usage, brace style) so the repo reads as one consistent style regardless of which milestone/session wrote a given file.
- A root `LICENSE` file (MIT, matching your other vectorloom repos) from the very first commit.

## API design basics

- List endpoints (`GET /v1/products`, etc.) support paging (`skip`/`take` or cursor-based) from the start, not bolted on later.
- Logs never contain full secrets or payment data — `FakePaymentGateway` logs a masked card token (e.g. last 4 digits only), never the full value, modeling how a real payment integration must behave.

## Repo & solution layout

One repo, but a single solution per independently deployable service instead of one giant root solution. This matters for maintainability and incremental delivery: each service can be opened, built, tested, and deployed in isolation. The repo is structured as a set of bounded contexts, not a monolith with hidden coupling.

Every data-owning service owns a locally private domain model and has a distinct set of persistence concerns. That means `Orders.Domain` contains the order aggregate, state transitions, and EF Core entity configuration for the order system. `Orders.Contracts` contains the wire-format DTOs the API exposes to callers and to other services when they need to integrate with the boundary. `Orders.Infrastructure` contains the DbContext, repositories, and data-access plumbing. `Orders.Api` contains the HTTP and application layer: HTTP endpoints, validation, MediatR handlers, and explicit DTO-to-domain mapping.

This split is important: `Contracts` are safe to share across service boundaries because they are intentionally designed as stable API contracts. `Domain` is not safe to share because it leaks the owning service's internal data model and persistence assumptions across service boundaries. Sharing a service's domain would tightly couple services together and create an anti-pattern similar to sharing a database schema without an explicit contract boundary.

The fact that each service has its own solution mirrors real deployment boundaries: the domain and API live together in one service, while common infrastructure and integration code live in the shared-building-blocks project set.
