# Build Instructions — Order Processing Reference Architecture (.NET 10)

> These are the original prompts as written. Where they disagree with docs/architecture.md, the architecture doc reflects what was actually built and tested.

**Repo:** `vectorloom/mesh-loom`

How to use this doc: it's broken into **milestones**. Paste one milestone's "Prompt for Claude Code" block into Claude Code, let it finish, review/build/run, then move to the next milestone. Milestone 0 creates the repo and pushes it to GitHub, and copies the architecture doc in, so every later milestone's prompt can just say "see `docs/architecture.md`" instead of re-explaining the whole system.

Global conventions used throughout (Claude Code should follow these in every milestone):
- Target framework `net10.0`, nullable reference types enabled, implicit usings enabled.
- EF Core for data access, SQL Server as the database engine (via Docker locally).
- One `docker-compose.yml` at the repo root that grows with each milestone — every new service gets added to it.
- Structured logging via Serilog in every service from the start.
- **No single root solution, and no service is a single project.** See "Repo & solution layout" below.

---

## Repo & solution layout

Two structural rules, both aimed at matching real-world .NET microservices practice rather than sample-app shortcuts:

1. **One solution per independently deployable service.**
2. **Inside a service, entity/domain models and wire-format DTOs are never the same class, and each lives in its own library project.** An EF Core entity never travels over HTTP, and no other service ever references another service's EF entities directly.

### The three project shapes a service can have

Not every service needs every layer — how much a service gets depends on what it actually does.

**Full bounded-context services** (own a real domain and a database): `Orders.Api`, `Inventory.Api`, `Shipping.Api`. Each gets four library/host projects:
- **`<X>.Domain`** — entity classes, enums, value objects, domain logic. Plain C#, no EF Core or ASP.NET references. Private to the owning service — nothing outside this service's own solution ever references it.
- **`<X>.Contracts`** — the public DTOs for this service's API (e.g. `CreateOrderRequest`, `OrderResponse`). This is what other services reference to call this service, the same way you'd depend on a small client SDK for a real external API. **This is the one project deliberately reused across solution boundaries.**
- **`<X>.Infrastructure`** — the EF Core `DbContext`, entity configurations, and migrations. References `<X>.Domain` only.
- **`<X>.Api`** — the thin host: minimal API/controllers, MediatR handlers, DI composition. References `<X>.Domain`, `<X>.Infrastructure`, and `<X>.Contracts` — and **maps Domain entities to/from Contracts DTOs at the boundary; it never returns a Domain entity directly from an endpoint.**

**Thin / external-system-stand-in services** (no bounded-context domain worth modeling, just a wire contract): `LegacyErp.Adapter`, `FakePaymentGateway`, `FakeShippingCarrier`. Each gets two projects:
- **`<X>.Contracts`** — the (deliberately ugly, in LegacyErp's case) DTOs describing this fake system's wire format.
- **`<X>`** — the host, referencing its own `.Contracts`. These represent systems we don't own architecturally, so there's no domain layer to extract — just something that persists or echoes back whatever it's given.

**Pure consumers** (no data of their own, just call other services): `Storefront.Web`, `Workers.Payment`, `Workers.Inventory`, `Workers.Shipping`, `Workers.Notification`, `OrderFulfillment.Orchestrator`, `api-gateway`. Each is a single host project that references the `.Contracts` project(s) of whatever it calls, instead of hand-rolling request/response types — e.g. `Workers.Inventory` references `Inventory.Contracts` so its HTTP calls to `Inventory.Api` are strongly typed against the exact same DTOs `Inventory.Api` itself uses.

**Shared, non-deployable infrastructure**: `shared-building-blocks` (`Integration.EventBus`, `BuildingBlocks.Messaging`, `BuildingBlocks.Observability`, `Processing.Rules`) — genuinely common code with no single owning bounded context, unchanged in spirit from a Domain/Contracts split.

### Why Contracts is different from Domain

Worth being explicit about, since getting this backwards is a real anti-pattern, not just a style nit: letting another service reference your *Domain* — your EF Core entities — silently turns microservices into a distributed monolith, because now two services are coupled to the same schema and can't change independently. Referencing another service's *Contracts* is fine and normal — it's the same relationship as depending on a versioned client SDK for a real external API, which is exactly how `FakePaymentGateway.Contracts` and `FakeShippingCarrier.Contracts` are meant to read (as if they were a `Stripe.net`-style SDK package). Here, Contracts projects are pulled in via a plain project reference for simplicity — same tradeoff already noted for `shared-building-blocks` — where a real multi-team org would more likely publish a service's Contracts as its own versioned NuGet package so consumers can pin a version instead of always building against latest. Worth an ADR in Milestone 7.

### Folder tree

```
/services
  /storefront-web
    Storefront.sln
    /src/Storefront.Web                 (references Orders.Contracts, Inventory.Contracts)
    /tests/Storefront.Web.Tests
  /orders-api
    Orders.sln
    /src/Orders.Domain
    /src/Orders.Contracts
    /src/Orders.Infrastructure
    /src/Orders.Api
    /tests/Orders.Domain.Tests           (unit tests, no external dependencies)
    /tests/Orders.Api.Tests              (integration tests — WebApplicationFactory + Testcontainers)
  /order-fulfillment-orchestrator
    OrderFulfillment.sln
    /src/OrderFulfillment.Orchestrator   (references Orders/Inventory/Shipping/FakePaymentGateway/FakeShippingCarrier .Contracts)
    /tests/OrderFulfillment.Tests
  /workers-payment
    Workers.Payment.sln
    /src/Workers.Payment                 (references FakePaymentGateway.Contracts)
    /tests/Workers.Payment.Tests
  /workers-inventory
    Workers.Inventory.sln
    /src/Workers.Inventory               (references Inventory.Contracts)
    /tests/Workers.Inventory.Tests
  /workers-shipping
    Workers.Shipping.sln
    /src/Workers.Shipping                (references Shipping.Contracts, FakeShippingCarrier.Contracts)
    /tests/Workers.Shipping.Tests
  /workers-notification
    Workers.Notification.sln
    /src/Workers.Notification            (references Orders.Contracts)
    /tests/Workers.Notification.Tests
  /inventory-api
    Inventory.Api.sln
    /src/Inventory.Domain
    /src/Inventory.Contracts
    /src/Inventory.Infrastructure
    /src/Inventory.Api
    /tests/Inventory.Domain.Tests
    /tests/Inventory.Api.Tests
  /shipping-api
    Shipping.Api.sln
    /src/Shipping.Domain
    /src/Shipping.Contracts
    /src/Shipping.Infrastructure
    /src/Shipping.Api
    /tests/Shipping.Domain.Tests
    /tests/Shipping.Api.Tests
  /legacy-erp-adapter
    LegacyErp.Adapter.sln
    /src/LegacyErp.Contracts
    /src/LegacyErp.Adapter
    /tests/LegacyErp.Tests
  /fake-payment-gateway
    FakePaymentGateway.sln
    /src/FakePaymentGateway.Contracts
    /src/FakePaymentGateway
    /tests/FakePaymentGateway.Tests
  /fake-shipping-carrier
    FakeShippingCarrier.sln
    /src/FakeShippingCarrier.Contracts
    /src/FakeShippingCarrier
    /tests/FakeShippingCarrier.Tests
  /api-gateway                           (added in Milestone 7 — no Contracts of its own, just routes)
    Gateway.sln
    /src/Gateway
    /tests/Gateway.Tests
  /shared-building-blocks
    BuildingBlocks.sln
    /src/Integration.EventBus
    /src/BuildingBlocks.Messaging
    /src/BuildingBlocks.Observability
    /src/Processing.Rules
    /tests/Integration.EventBus.Tests
    /tests/Processing.Rules.Tests
/infra
  docker-compose.yml
  servicebus-config/
/docs
  architecture.md
  coding-standards.md
  adr/
README.md
LICENSE
Directory.Build.props
Directory.Packages.props
.editorconfig
global.json
build-all.sh
.gitignore
```

That's 13 solutions and roughly 35 projects total by the end — noticeably more scaffolding than a single-project-per-service layout, but this is genuinely what a real enterprise .NET microservices repo looks like, which is the point.

**Docker build context** is unchanged in principle but now matters even more: a service's Dockerfile needs to reach not just `shared-building-blocks` but also any other service's `.Contracts` folder it references, so every service builds with the **repo root** as the Docker build context (`context: .`, `dockerfile: services/<name>/Dockerfile` in docker-compose), never the service's own folder. Flagged explicitly in every milestone that adds a Dockerfile.

**EF Core migrations** now target a project that isn't the startup project, since `<X>.Infrastructure` holds the `DbContext` but `<X>.Api` is what runs — migration commands need both flags, e.g. `dotnet ef migrations add InitialCreate --project services/inventory-api/src/Inventory.Infrastructure --startup-project services/inventory-api/src/Inventory.Api`. Called out in Milestone 1, the first milestone that actually adds a migration.

`global.json` at the repo root pins the .NET SDK version so all solutions build consistently. `build-all.sh` loops over every `services/*/*.sln` and runs `dotnet build` (and later `dotnet test`), since there's no single root solution to build everything at once.

---

Also apply the **Coding & Architecture Standards** below to every milestone. Milestone 0 writes them to `docs/coding-standards.md` as the canonical reference; every later milestone's prompt just says "follow docs/coding-standards.md" instead of repeating them.

### Coding & Architecture Standards (write to docs/coding-standards.md in Milestone 0)

**API & error handling**
- Every error response uses RFC 7807 `ProblemDetails` (`services.AddProblemDetails()` plus a global exception-handling middleware/filter) — no bare 500s or raw stack traces leaking to callers.
- Consistent status codes: 200/201/204 for success, 400 for request/validation errors, 404 for not found, 409 for conflicts, 422 for business-rule violations (e.g. insufficient stock), 500 reserved for genuinely unexpected failures.
- API versioning via `Asp.Versioning.Http`, routes prefixed `/v1/...`, from the first endpoint written.
- FluentValidation validates every inbound command/request DTO (from the relevant `.Contracts` project) at the boundary, before any domain or business logic runs.
- Every service exposes `/health` (liveness) and `/health/ready` (readiness — actually checks its DB and Service Bus connectivity) via `Microsoft.Extensions.Diagnostics.HealthChecks`; wire these into docker-compose `healthcheck:` blocks so `docker compose ps` shows real health, not just "running."
- An API endpoint's method signature returns a `.Contracts` DTO, never a `.Domain` entity — mapping happens explicitly in the `.Api` project (a small mapper class or extension methods is enough; AutoMapper is optional, not required).

**Automated testing**
- A milestone that only says "confirm manually" isn't done — every milestone that adds logic adds automated tests for that logic in the same milestone. Use xUnit throughout.
- Full bounded-context services (Orders/Inventory/Shipping) split tests by layer: `<X>.Domain.Tests` for fast unit tests with no external dependencies (entities, domain logic), `<X>.Api.Tests` for integration tests (`WebApplicationFactory<Program>` + **Testcontainers** for SQL Server and the Service Bus emulator). Thinner services use a single `<X>.Tests` project.
- Unit tests cover MediatR handlers, FluentValidation validators, and the business-rule/fraud-check logic in isolation.
- The saga's compensation path (Milestone 4) gets an automated integration test, not just a manual "force a decline and eyeball it" check: assert that a forced payment decline results in the inventory reservation being released and the order ending in `Failed`/`Compensated`.
- Every idempotent endpoint (per "Data consistency & resilience" above) gets a test that calls it twice with the same key and asserts no duplicate was created. Every entity with a concurrency token gets a test that two conflicting updates produce a `409 Conflict`, not a lost update.
- `build-all.sh` should grow a `dotnet test` pass alongside its `dotnet build` pass once the first test project exists.

**Security hardening**
- No secrets (connection strings, passwords, keys) are ever committed. Use .NET user-secrets per project locally, and a gitignored `.env` file for docker-compose container secrets; the README documents which secrets are required, without values.
- `UseHttpsRedirection()` and dev certs enforced on every service; docs/architecture.md notes that a real Azure deployment would terminate TLS at the gateway instead.
- EF Core only — no raw or concatenated SQL anywhere, closing off injection by construction. Validate and cap payload sizes on every POST endpoint.
- Service-to-service calls between the Enterprise Systems APIs and the Processing-layer workers/saga are not left wide open even locally: protect them with a shared local API key or client-credentials token validated via middleware (separate from the partner-facing OAuth flow on Orders.Api), noting that a real Azure deployment would replace this with managed identities.

**Data consistency & resilience (event-driven correctness)**
- **Transactional outbox, not a bare dual write.** Any handler that both writes to its own database and publishes an integration event does so as one atomic unit — this is **not** a "your call" choice; it's mandatory wherever it applies. Publish-after-save as two independent operations is the well-known "dual write" bug: a crash between them either loses the event or publishes one for an order that was never actually persisted. Orders.Api's `OrderPlaced` event has two independent destinations (Service Bus for the saga trigger and command queues, Event Grid for the notifications/analytics fan-out — see docs/architecture.md section 2), so it uses two independently-scoped outbox mechanisms in the same database transaction: MassTransit's EF Core transactional outbox (`AddEntityFrameworkOutbox`) for the Service Bus leg, and a small hand-rolled EF Core outbox table + dispatcher for the Event Grid leg (built on the official Azure.Messaging.EventGrid SDK, since MassTransit doesn't have a first-class Event Grid transport). Each is simple and well-understood on its own; stretching one mechanism to cover a transport it wasn't built for would be the actual anti-pattern.
- **Idempotent consumers.** Service Bus, like virtually every message broker, is at-least-once delivery — every consumer will eventually see a duplicate (a redelivery after a crash before the lock renews, a retry after a transient failure). Every state-changing Enterprise Systems endpoint the workers/saga call (`POST /v1/reservations`, `POST /v1/charges`, `POST /v1/shipments`, `POST /v1/carrier/shipments`) is idempotent, keyed by OrderId or an explicit `Idempotency-Key` header — the same pattern Stripe uses in real life, fittingly, since `FakePaymentGateway` stands in for exactly that kind of API. Calling it twice with the same key returns the existing result rather than creating a duplicate.
- **Dead-letter awareness.** Every queue/subscription sets an explicit `MaxDeliveryCount`; a message that exceeds it dead-letters automatically rather than looping forever, and the worker that last handled it logs a distinct, alertable event when that happens. Automated DLQ reprocessing tooling is out of scope for the sample, but the operational runbook (inspect the DLQ via the Service Bus emulator's admin tooling, decide resubmit vs. discard) is documented in docs/architecture.md.
- **Optimistic concurrency.** `Order`, `Product`/`StockReservation`, and `Shipment` each carry a concurrency token (EF Core `[Timestamp]`/`IsRowVersion()`); a conflicting concurrent update throws `DbUpdateConcurrencyException`, which the Api layer maps to `409 Conflict` (ProblemDetails), never a bare 500.
- **Resilience beyond retry.** Every outbound `HttpClient` gets an explicit timeout policy alongside its Polly retry/circuit-breaker — a retry loop with no timeout can still hang indefinitely on a stuck call.
- **Event schema versioning.** Integration events (`OrderPlaced`, etc.) only change additively (new optional fields); a breaking change ships as a new event type (`OrderPlacedV2`) rather than mutating the existing contract in place, so existing subscribers don't silently break.
- **Graceful shutdown.** Worker `BackgroundService`s respect the host's shutdown `CancellationToken` and let an in-flight message finish (or explicitly abandon its lock) instead of being killed mid-processing.
- **Database per service, for real.** All data-owning services share one SQL Server *container* locally for convenience, but never one *database* — each connects to its own database (`OrdersDb`, `InventoryDb`, `ShippingDb`, ...) using its own least-privilege SQL login, never the `sa` account, and no service's code ever queries another service's database directly. docs/architecture.md notes a real deployment would likely use separate Azure SQL databases, or separate servers, per service.
- **Migration strategy.** Development applies pending migrations automatically at startup (`dbContext.Database.MigrateAsync()`) for convenience; docs/architecture.md notes a real deployment would instead run migrations as a separate one-off step (an EF Core migration bundle or an init job) before rolling out new instances, to avoid multiple scaled-out replicas racing to apply the same migration concurrently.

**Multi-project repo hygiene**
- A root `Directory.Build.props` centralizes the MSBuild properties every one of the ~35 projects would otherwise repeat (`TargetFramework net10.0`, `Nullable enable`, `ImplicitUsings enable`, `LangVersion latest`) — not restated per-project.
- A root `Directory.Packages.props` turns on [Central Package Management](https://learn.microsoft.com/nuget/consume-packages/central-package-management) (`ManagePackageVersionsCentrally=true`), so every `PackageReference` across every project is version-pinned in exactly one place instead of 35 places silently drifting.
- A root `.editorconfig` sets baseline .NET code-style conventions (naming, `var` usage, brace style) so the repo reads as one consistent style regardless of which milestone/session wrote a given file.
- A root `LICENSE` file (MIT, matching your other vectorloom repos) from the very first commit.

**API design basics**
- List endpoints (`GET /v1/products`, etc.) support paging (`skip`/`take` or cursor-based) from the start, not bolted on later.
- Logs never contain full secrets or payment data — `FakePaymentGateway` logs a masked card token (e.g. last 4 digits only), never the full value, modeling how a real payment integration must behave.

---

## Milestone 0 — Repo, per-service solution skeletons, GitHub push, local infra

**Goal:** thirteen solutions, ~35 projects in the Domain/Contracts/Infrastructure/Api shape above, all empty-but-building, a docker-compose file that boots SQL Server + the Azure Service Bus emulator + Seq + the .NET Aspire Dashboard, and the repo pushed to GitHub.

### Prompt for Claude Code

```
Create a new sample order-processing system demonstrating a layered,
event-driven architecture (Experience -> Integration -> Processing ->
Enterprise Systems, with cross-cutting Observability & Governance), using
.NET 10 throughout. This repo deliberately uses ONE SOLUTION PER
INDEPENDENTLY DEPLOYABLE SERVICE, and inside each service that owns data,
entity/domain models and wire-format DTOs are split into their own
separate library projects (never the same class, never referenced across
a service boundary in the Domain direction). Do the following:

1. Initialize a git repo in the current empty directory.

2. Create the full folder/project structure below. Every project is
   skeletal for now (just enough to compile, correct project references
   wired up per the shape described) — I'll fill in real logic in later
   milestones. There is deliberately NO root-level solution referencing
   everything:

   /services
     /storefront-web                  Storefront.sln
       src/Storefront.Web (ASP.NET Core MVC)
       tests/Storefront.Web.Tests
     /orders-api                      Orders.sln
       src/Orders.Domain, src/Orders.Contracts, src/Orders.Infrastructure, src/Orders.Api
       tests/Orders.Domain.Tests, tests/Orders.Api.Tests
     /order-fulfillment-orchestrator  OrderFulfillment.sln
       src/OrderFulfillment.Orchestrator (Azure Functions isolated worker, Durable Task extension)
       tests/OrderFulfillment.Tests
     /workers-payment                 Workers.Payment.sln
       src/Workers.Payment (.NET Worker Service)
       tests/Workers.Payment.Tests
     /workers-inventory                Workers.Inventory.sln
       src/Workers.Inventory
       tests/Workers.Inventory.Tests
     /workers-shipping                 Workers.Shipping.sln
       src/Workers.Shipping
       tests/Workers.Shipping.Tests
     /workers-notification             Workers.Notification.sln
       src/Workers.Notification
       tests/Workers.Notification.Tests
     /inventory-api                    Inventory.Api.sln
       src/Inventory.Domain, src/Inventory.Contracts, src/Inventory.Infrastructure, src/Inventory.Api
       tests/Inventory.Domain.Tests, tests/Inventory.Api.Tests
     /shipping-api                     Shipping.Api.sln
       src/Shipping.Domain, src/Shipping.Contracts, src/Shipping.Infrastructure, src/Shipping.Api
       tests/Shipping.Domain.Tests, tests/Shipping.Api.Tests
     /legacy-erp-adapter                LegacyErp.Adapter.sln
       src/LegacyErp.Contracts, src/LegacyErp.Adapter
       tests/LegacyErp.Tests
     /fake-payment-gateway              FakePaymentGateway.sln
       src/FakePaymentGateway.Contracts, src/FakePaymentGateway
       tests/FakePaymentGateway.Tests
     /fake-shipping-carrier             FakeShippingCarrier.sln
       src/FakeShippingCarrier.Contracts, src/FakeShippingCarrier
       tests/FakeShippingCarrier.Tests
     /shared-building-blocks           BuildingBlocks.sln
       src/Integration.EventBus, src/BuildingBlocks.Messaging,
       src/BuildingBlocks.Observability, src/Processing.Rules
       tests/Integration.EventBus.Tests, tests/Processing.Rules.Tests
   /infra
     docker-compose.yml
     servicebus-config/
   /docs
     architecture.md
     coding-standards.md
   /seed-data
     zava-diy-products.seed.json  (88 real products, provided by me — see step 2a)
     NOTICE-ZAVA.md               (MIT attribution for the seed data, provided by me)
   README.md
   LICENSE                (MIT, matching my other vectorloom repos)
   Directory.Build.props  (centralizes TargetFramework net10.0, Nullable enable,
                            ImplicitUsings enable, LangVersion latest for every project)
   Directory.Packages.props (ManagePackageVersionsCentrally=true — Central Package
                            Management, so package versions are pinned in one place)
   .editorconfig           (baseline .NET code-style conventions)
   global.json   (pin the .NET 10 SDK version so every solution builds consistently)
   build-all.sh  (loops over every services/*/*.sln and runs `dotnet build`)
   .gitignore

   I'm providing two files as part of this prompt: `zava-diy-products.seed.json`
   and `NOTICE-ZAVA.md` (pasted below). Create the `/seed-data` folder and save
   them there verbatim — don't regenerate or paraphrase them, they're
   real third-party data with a license notice that has to stay intact.
   Milestone 1 will load `zava-diy-products.seed.json` into Inventory.Api's
   seed data.

   Wire up project references now even though the projects are empty: each
   full bounded-context service's Api project references its own Domain,
   Infrastructure, and Contracts; each Infrastructure references its own
   Domain; do NOT add any cross-service references yet in Milestone 0 —
   those get added in the milestone that actually needs them, following
   the pattern in docs/coding-standards.md ("Repo & solution layout").

   Because of Directory.Build.props and Directory.Packages.props, no
   individual .csproj needs to restate TargetFramework/Nullable/
   ImplicitUsings, and no PackageReference needs a Version attribute — set
   these up now so every later milestone's projects inherit them
   automatically.

   All projects target net10.0, nullable enable, implicit usings enable.
   `./build-all.sh` must succeed (all 13 solutions build) with zero real
   logic in any project yet — just renamed default templates.

3. Write /docs/architecture.md with the content I'll paste below (verbatim),
   and /docs/coding-standards.md with the "Coding & Architecture Standards"
   content that follows this prompt (also verbatim) — this includes the
   full "Repo & solution layout" explanation (one solution per service,
   Domain vs Contracts vs Infrastructure vs Api, why Contracts is safe to
   share across services and Domain is not). Every later milestone refers
   back to docs/coding-standards.md instead of repeating this.

4. Write /infra/docker-compose.yml with these services:
   - sqlserver: mcr.microsoft.com/mssql/server:2022-latest, SA password via
     env var, a named volume for data, port 1433 exposed. This one container
     will host a SEPARATE database per data-owning service (OrdersDb,
     InventoryDb, ShippingDb, ...) — database creation and each service's
     own least-privilege SQL login happen in the milestone that builds that
     service (starting in Milestone 1), not here; this step just brings up
     the shared container.
   - servicebus-emulator: mcr.microsoft.com/azure-messaging/servicebus-emulator,
     plus its required mcr.microsoft.com/azure-sql-edge companion container
     for the emulator's own metadata store (per Microsoft's documented
     docker-compose pattern for this emulator — look this up if unfamiliar,
     it requires ACCEPT_EULA=Y and a Config.json mounted in defining the
     queues/topics/subscriptions). Create /infra/servicebus-config/Config.json
     with placeholder queues: payment-queue, inventory-queue, shipping-queue,
     and order-placed-trigger (this last one is what the saga, or
     temporarily a worker in Milestone 3, listens to for the "an order was
     placed, start reliable processing" signal — deliberately on Service
     Bus, not Event Grid, since this is core business processing that
     needs at-least-once/ordered delivery, not fan-out notification
     semantics).
   - eventgridemulator: workleap/eventgridemulator (an open-source,
     community-maintained Event Grid emulator — see docs/architecture.md
     for why it's trustworthy enough to use here and its known caveats),
     port 6500 exposed, with a mounted appsettings.json defining a Custom
     Topic "order-events" with two subscriptions demonstrating BOTH
     delivery models the emulator supports: "notifications" uses PULL
     delivery (consumed via the SDK's ReceiveCloudEventsAsync by
     Workers.Notification, wired up in Milestone 3 — no inbound HTTP
     endpoint needed on a background worker) and "analytics" uses PUSH
     delivery to a webhook — point it at a tiny generic HTTP echo/logging
     container (e.g. mendhak/http-https-echo) added as its own
     "analytics-sink" service in this docker-compose step, just enough to
     prove fan-out to a second, independent subscriber without writing any
     bespoke code for something that isn't meant to be a real service. The
     official Azure.Messaging.EventGrid .NET SDK will be pointed at
     http://eventgridemulator:6500 locally later; note that in
     docker-compose.
   - analytics-sink: mendhak/http-https-echo (or an equivalent minimal
     open-source HTTP echo/logging image), just logging whatever the
     Event Grid emulator pushes to it — this is deliberately not a real
     .NET service, see above.
   - seq: datalust/seq, port 5341 for ingestion and 8080 for the UI, accept
     EULA via env var.
   - aspire-dashboard: mcr.microsoft.com/dotnet/aspire-dashboard, exposing
     its OTLP endpoint and dashboard UI port, with anonymous access enabled
     for local dev (do not do this in a real deployment, only local).
   No application services go into docker-compose yet — those get added
   one at a time as each is actually implemented, starting in Milestone 1.
   Add a top-level README.md that explains how to run `docker compose up`
   from /infra, lists the ports/URLs for Seq, the Aspire Dashboard, and the
   Service Bus emulator's connection string, and briefly explains the
   one-solution-per-service layout and the Domain/Contracts/Infrastructure/
   Api split, pointing at docs/architecture.md and docs/coding-standards.md.

5. Create a .gitignore appropriate for a multi-solution .NET repo (bin/,
   obj/, .vs/, appsettings.Development.json secrets pattern, etc.)

6. Commit everything, then create a new GitHub repository named "mesh-loom"
   under the vectorloom GitHub org (e.g. `gh repo create vectorloom/mesh-loom
   --public --source=. --remote=origin`) using the gh CLI (ask me to run
   `gh auth login` first if not already authenticated), set it as the origin
   remote, and push the initial commit to main.

Confirm at the end that `./build-all.sh` succeeds for all 13 solutions and
`docker compose -f infra/docker-compose.yml up` starts all four infra
containers cleanly.
```

**Paste the full contents of `architecture-design.md` (the project doc I already gave you) after that prompt**, so Claude Code has the complete layer-by-layer mapping to write into `docs/architecture.md` — **and also paste the "Coding & Architecture Standards" section above, including all of "Repo & solution layout,"** so it can write `docs/coding-standards.md`. **Also attach (or paste the contents of) `zava-diy-products.seed.json` and `NOTICE-ZAVA.md`** so Claude Code can save them into `/seed-data` as described in step 2 — both files are provided alongside this document.

**Stop here and verify before continuing:** all 13 solutions build via `./build-all.sh`, `docker compose up` brings up all 4 infra containers healthy, GitHub repo exists with the initial commit pushed.

---

## Milestone 1 — Enterprise Systems layer

**Goal:** the "bottom" of the architecture working standalone: Inventory.Api, Shipping.Api, LegacyErp.Adapter, FakePaymentGateway, FakeShippingCarrier, each with real Domain/Contracts/Infrastructure (where applicable) + EF Core + SQL Server, each independently callable via Swagger/OpenAPI, each with its own Dockerfile added to docker-compose.

### Prompt for Claude Code

```
Refer to docs/architecture.md for context (Enterprise Systems layer row)
and docs/coding-standards.md for error handling, health checks, testing,
security conventions, the Domain/Contracts/Infrastructure/Api split, and
the Docker build-context rule (repo root as context, service Dockerfile
path) — this milestone isn't done until its unit and integration tests
pass.

In this milestone, implement these five services for real, each inside
its own existing solution from Milestone 0:

- Inventory.Api (services/inventory-api): Inventory.Domain gets Product
  and StockReservation entities, each with an EF Core concurrency token
  (`[Timestamp]`/`IsRowVersion()`) per docs/coding-standards.md. Inventory.Contracts
  gets the DTOs: ProductResponse, ReserveStockRequest, ReservationResult.
  Inventory.Infrastructure gets an InventoryDbContext (EF Core Code-First,
  connecting to its own InventoryDb database on the shared sqlserver
  container, via its own least-privilege SQL login created in the
  migration/startup script — not the sa account) with a migration
  (`dotnet ef migrations add InitialCreate --project
  services/inventory-api/src/Inventory.Infrastructure --startup-project
  services/inventory-api/src/Inventory.Api`), seeded on Development startup
  from `/seed-data/zava-diy-products.seed.json` (created in Milestone 0) —
  88 real DIY-retail products spanning 9 categories (Electrical, Garden &
  Outdoor, Hand Tools, Hardware, Lumber & Building Materials, Paint &
  Finishes, Plumbing, Power Tools, Storage & Organization), sourced from
  Microsoft's MIT-licensed Zava DIY sample dataset (attribution in
  `/seed-data/NOTICE-ZAVA.md` — retain it, don't rename or strip it).
  Map each seed record's `sku`/`name`/`description`/`price`/`stockLevel`
  onto the `Product` entity directly, and fold `category`/`subcategory`
  into `Product` too (add the columns) so `GET /v1/products` can expose
  them — real category/subcategory values make the paging and filtering
  demo feel authentic instead of `Product 1`, `Product 2`, ... placeholder
  data. Inventory.Api exposes: GET
  /v1/products (paged via skip/take query params), GET /v1/products/{id},
  POST /v1/reservations (reserve stock for an order — idempotent, keyed by
  OrderId: calling it twice for the same order returns the existing
  reservation instead of double-reserving; returns success/insufficient-stock),
  POST /v1/reservations/{id}/release (compensation endpoint for the saga,
  also idempotent — releasing an already-released reservation is a no-op,
  not an error) — all returning Inventory.Contracts DTOs, mapped from
  Inventory.Domain entities in the Api project, never returning Domain
  entities directly. A conflicting concurrent update to a reservation
  returns 409 Conflict (ProblemDetails).

- Shipping.Api (services/shipping-api): same shape. Shipping.Domain gets a
  Shipment entity with a concurrency token. Shipping.Contracts gets
  CreateShipmentRequest, ShipmentResponse. Shipping.Infrastructure gets a
  ShippingDbContext (its own ShippingDb database, own least-privilege
  login) + migration. Shipping.Api exposes POST /v1/shipments (idempotent,
  keyed by OrderId), GET /v1/shipments/{orderId}.

- LegacyErp.Adapter (services/legacy-erp-adapter): LegacyErp.Contracts
  gets a deliberately old-style flat DTO (e.g. SubmitOrderRecordRequest
  with fields like ORDR_ID, CUST_NM, TOT_AMT) to simulate a legacy
  system's contract. LegacyErp.Adapter exposes POST
  /erp/SubmitOrderRecord accepting that DTO, and just logs + stores what
  it receives (simple EF Core table or even a flat file — your call,
  this service intentionally has no rich domain model). This exists so a
  later milestone can show a transformation/anti-corruption layer mapping
  our clean Orders.Contracts shape into this ugly one.

- FakePaymentGateway (services/fake-payment-gateway): FakePaymentGateway.Contracts
  gets ChargeRequest, ChargeResult, RefundRequest. FakePaymentGateway
  exposes POST /v1/charges (accepts an `Idempotency-Key` header — the
  same pattern real payment gateways like Stripe use — calling it twice
  with the same key returns the original result instead of charging
  twice; deterministic decline logic: decline if amount > 5000, approve
  otherwise, plus a random ~5% decline rate you can toggle off for demos)
  and POST /v1/charges/{id}/refund (also idempotent). Every log line
  involving a card token logs only a masked form (e.g. last 4 characters),
  never the full token — per docs/coding-standards.md, modeling how a real
  payment integration must handle log hygiene.

- FakeShippingCarrier (services/fake-shipping-carrier): FakeShippingCarrier.Contracts
  gets CreateCarrierShipmentRequest, CarrierShipmentResult (tracking
  number, estimated delivery date). FakeShippingCarrier exposes POST
  /v1/carrier/shipments (idempotent via Idempotency-Key header).

Each service: Swagger/OpenAPI enabled, Serilog structured logging writing
to console + Seq (via the Seq sink, pointed at the seq container from
docker-compose), and its own Dockerfile using the repo root as build
context (per docs/coding-standards.md). Add all five to
infra/docker-compose.yml as buildable services (`context: .`,
`dockerfile: services/<name>/Dockerfile`) so the whole system can run with
one `docker compose up`.

Update docs/architecture.md's "Enterprise Systems" section with the actual
endpoint list and DTO names for each service if they differ from the plan.

Confirm each API starts, Swagger UI loads, a manual curl/httpie call to
each main endpoint works against the dockerized SQL Server, and that
calling one of the idempotent POST endpoints twice with the same key
returns the same result instead of creating a duplicate.

Write unit tests (per docs/coding-standards.md) for: the concurrency-token
conflict behavior on at least one entity, and the idempotent-duplicate-call
behavior on at least one endpoint.
```

**Stop here and verify:** all 5 services run via docker-compose, Swagger reachable for each, the 88 real Zava DIY products are seeded and visible via `GET /v1/products`, logs visible in Seq, `./build-all.sh` still green.

---

## Milestone 2 — Event bus abstraction + Orders API

**Goal:** the core of the Integration layer — `IIntegrationEventBus` (in shared-building-blocks), its Service Bus emulator implementation, and Orders.Api with its own Domain/Contracts/Infrastructure that accepts an order and publishes `OrderPlaced`.

### Prompt for Claude Code

```
Refer to docs/architecture.md — Integration layer section and section 2
("Event Grid locally: a community emulator, used deliberately and
transparently") — and docs/coding-standards.md throughout, including the
Domain/Contracts/Infrastructure/Api split and the cross-solution
project-reference pattern. This milestone isn't done until its unit and
integration tests pass.

1. In services/shared-building-blocks (BuildingBlocks.sln), implement the
   Integration.EventBus project:
   - IIntegrationEvent (marker interface with EventId, OccurredAtUtc)
   - OrderPlaced, OrderCancelled event records (these are the shared,
     genuinely-common wire contracts for async messaging — the one thing
     that legitimately lives in shared-building-blocks rather than a
     single service's own Contracts project, since no one service "owns"
     an event other services react to)
   - IIntegrationEventBus with PublishAsync<T>(T event) — this single call
     is what Orders.Api uses; under the hood it fans out to TWO real
     transports, because this event has two genuinely different kinds of
     subscriber (see docs/architecture.md section 2):
     - A MassTransit-based Service Bus implementation, configured against
       the Service Bus emulator's connection string, publishing to the
       order-placed-trigger queue (the saga's reliable start signal) and
       the named command queues (payment-queue, inventory-queue,
       shipping-queue). Use MassTransit specifically (not raw
       Azure.Messaging.ServiceBus) so Orders.Api can use its EF Core
       transactional outbox in step 2.
     - An Event-Grid-based implementation using the official
       Azure.Messaging.EventGrid SDK's EventGridPublisherClient, pointed
       at http://eventgridemulator:6500 locally (real Event Grid's
       endpoint in Azure, via configuration), publishing to the
       "order-events" Custom Topic for the notifications/analytics
       fan-out.
     Wrap both in a small CompositeIntegrationEventBus so
     IIntegrationEventBus.PublishAsync looks like one call from Orders.Api's
     perspective, even though two independent deliveries happen underneath.
   Add unit tests for this project in tests/Integration.EventBus.Tests,
   part of BuildingBlocks.sln.

2. Build Orders.Api (services/orders-api):
   - Orders.Domain: Order and OrderLineItem entities, an OrderStatus enum
     (Pending, PendingReview, InventoryReserved, PaymentCharged, Shipped,
     Completed, Failed, Compensated), and a concurrency token on Order per
     docs/coding-standards.md.
   - Orders.Contracts: CreateOrderRequest, OrderResponse.
   - Orders.Infrastructure: OrdersDbContext (EF Core, its own OrdersDb
     database on the shared sqlserver container, its own least-privilege
     SQL login) + migration (`dotnet ef migrations add InitialCreate
     --project services/orders-api/src/Orders.Infrastructure
     --startup-project services/orders-api/src/Orders.Api`). Two outbox
     mechanisms live in this same DbContext, each scoped to the transport
     it actually delivers to (per docs/architecture.md section 2, "one
     real design consequence"): MassTransit's EF Core outbox
     (`AddEntityFrameworkOutbox`) for the Service Bus leg, and a small
     hand-rolled `EventGridOutboxMessages` table (EventId, EventType,
     PayloadJson, OccurredAtUtc, DispatchedAtUtc nullable) for the Event
     Grid leg, dispatched by a simple `EventGridOutboxDispatcher`
     BackgroundService that polls for undispatched rows and calls
     EventGridPublisherClient, marking each row dispatched on success. Both
     tables are created by the same InitialCreate migration.
   - Orders.Api: add a project reference to Integration.EventBus per the
     pattern in docs/coding-standards.md (`dotnet sln Orders.sln add
     ../shared-building-blocks/src/Integration.EventBus/Integration.EventBus.csproj`
     then `dotnet add src/Orders.Api reference ...`). MediatR for
     command/query handling: CreateOrderCommand, GetOrderQuery.
     FluentValidation validator for CreateOrderCommand (operating on the
     Orders.Contracts request DTO) wired in as a MediatR pipeline behavior
     (reject empty item lists, non-positive amounts, etc.). POST
     /v1/orders: validates, maps the request DTO to an Orders.Domain
     entity, and in a single `SaveChangesAsync` call persists the order as
     Pending AND writes to BOTH outboxes (the MassTransit outbox row for
     the Service Bus leg, the EventGridOutboxMessages row for the Event
     Grid leg) via CompositeIntegrationEventBus.PublishAsync — nothing is
     sent over the network synchronously inside the request; both
     dispatchers deliver after the transaction commits. Returns 201 with
     an OrderResponse. GET /v1/orders/{id}: maps the Domain entity to
     OrderResponse — a conflicting concurrent update elsewhere returns 409
     Conflict (ProblemDetails). A basic OAuth client-credentials protected
     route group representing the "partner interfaces" from the Experience
     layer (partners call this instead of the browser-facing storefront
     later).
   - Serilog + Seq logging, Swagger, own Dockerfile (repo root context),
     added to docker-compose, with the Event Grid emulator's connection
     details configured alongside the Service Bus emulator's.

3. Write automated integration tests (Testcontainers + throwaway
   consumers, per docs/coding-standards.md — not a manual check) in
   tests/Orders.Api.Tests proving: POST /v1/orders -> the order is
   persisted AND a message eventually lands on the Service Bus emulator's
   order-placed-trigger queue via its outbox, AND a corresponding event
   eventually reaches the Event Grid emulator's order-events topic via its
   outbox — plus a test that simulates one dispatcher failing/retrying
   (e.g. the relevant emulator briefly unavailable) and asserts the order
   row still exists with no duplicate ultimately delivered once that
   dispatcher's retries succeed, and that the OTHER dispatcher was
   unaffected by the first one's failure (the two outboxes are
   independent). Add unit tests in tests/Orders.Domain.Tests for the
   CreateOrderCommand validator and handler logic (whatever of it is pure
   enough to unit test) as well as the concurrency-conflict behavior.

Confirm docker compose up brings up Orders.Api alongside the Milestone 1
services and both emulators, and that creating an order produces a
visible message on the Service Bus queue AND a visible event on the Event
Grid topic.
```

**Stop here and verify:** an order can be POSTed, is persisted, a message appears on the Service Bus emulator's order-placed-trigger queue, and an event appears on the Event Grid emulator's order-events topic. `./build-all.sh` still green.

---

## Milestone 3 — Processing layer (workers + business rules)

### Prompt for Claude Code

```
Refer to docs/architecture.md — Processing layer section — and
docs/coding-standards.md throughout, including the cross-solution
project-reference pattern for Contracts projects. This milestone isn't
done until its unit and integration tests pass.

Implement the four worker services, each in its own existing solution
from Milestone 0, each a BackgroundService, each adding project
references per docs/coding-standards.md rather than hand-rolling request/
response types for the services they call.

**Confirmed in a Milestone 3 probe (see docs/architecture.md section 2a):
receive endpoints against the Service Bus emulator need no workaround.**
Reuse the shared `ServiceBusEmulatorSupport` helper Orders.Api already
uses for Workers.Payment's `Host(...)` configuration — MassTransit's
normal receive-endpoint topology verification works against the emulator
as-is (tested both with default topology verification and with
`ConfigureConsumeTopology = false`; both passed identically, so don't
bother setting that flag). The one real requirement: the queue a consumer
binds to must already exist in `Config.json` (Milestone 0) — nothing can
be auto-provisioned at runtime, since `ServiceBusAdministrationClient`
still doesn't get real answers back from the emulator (confirmed: port
5300 returns the same generic Atom feed for every path, management calls
included) — MassTransit just tolerates that when the queue already
exists. Also carry over the lowered entity-TTL default
(`LowerEntityDefaultsForEmulator`) the same helper already applies.
Turn the verification into a real `tests/Workers.Payment.Tests` case
rather than a one-off manual check, per docs/coding-standards.md.

- Workers.Payment (services/workers-payment): references
  Integration.EventBus and FakePaymentGateway.Contracts. Consumes
  payment-queue, calls FakePaymentGateway using its Contracts DTOs.

- Workers.Inventory (services/workers-inventory): references
  Integration.EventBus and Inventory.Contracts. Consumes inventory-queue,
  calls Inventory.Api using its Contracts DTOs.

- Workers.Shipping (services/workers-shipping): references
  Integration.EventBus, Shipping.Contracts, and
  FakeShippingCarrier.Contracts. Consumes shipping-queue, calls
  Shipping.Api and FakeShippingCarrier using their Contracts DTOs.

- Workers.Notification (services/workers-notification): references
  Integration.EventBus and Orders.Contracts. Unlike the other three, it
  doesn't consume Service Bus — it's a BackgroundService that pulls from
  the Event Grid emulator's "order-events" topic via its "notifications"
  subscription using the official SDK's pull-delivery operations
  (ReceiveCloudEventsAsync, then AcknowledgeCloudEventsAsync on success or
  ReleaseCloudEventsAsync on failure so it's redelivered) — this
  deliberately mirrors the same poll-and-acknowledge shape as the other
  workers' Service Bus consumption, just against a different transport, so
  the worker doesn't need to expose any inbound HTTP endpoint.

The Event Grid emulator's "analytics" subscription (Milestone 0) uses
push delivery to the analytics-sink echo container instead — that's
intentional, to demonstrate both delivery models the emulator supports;
nothing to build here, it already works once Orders.Api is publishing.

Each Service-Bus-consuming worker (Payment, Inventory, Shipping) uses
Polly for retry/circuit-breaker AND an explicit timeout on its outbound
HTTP calls (per docs/coding-standards.md), logs structured events to Seq
with correlation/order id included on every log line, sets an explicit
MaxDeliveryCount on the queue it consumes and logs a distinct alertable
event if a message it handled ends up dead-lettered, and respects the
host's shutdown CancellationToken so an in-flight message finishes (or its
lock is explicitly abandoned) instead of being killed mid-processing.
Workers.Notification applies the same retry/timeout/graceful-shutdown
principles to its Event Grid pull loop. Because the downstream endpoints
these workers call (Milestone 1) are idempotent, a worker safely
redelivering a message after a crash does not double-process it — no
separate dedup store is needed here specifically because idempotency
lives at the receiving API per docs/coding-standards.md.

In services/shared-building-blocks, implement Processing.Rules (add it to
BuildingBlocks.sln if not already scaffolded) with an NRules-based (or a
simple hand-rolled rules-as-code class if you'd rather avoid the extra
dependency — your call, document the choice) fraud-check rule: flag an
order for manual review if TotalAmount > 1000 AND this is the customer's
first order. In services/orders-api, add a project reference to
Processing.Rules and wire the rule into CreateOrderCommand's handler
(operating on the Orders.Domain entity, not the Contracts DTO) so flagged
orders get a "PendingReview" status instead of proceeding straight to
fulfillment. Add unit tests for this rule (in
tests/Processing.Rules.Tests) covering both the flagged and not-flagged
cases, plus unit tests for each worker's retry/circuit-breaker/timeout
behavior on a simulated downstream failure, and a test that redelivering
the same message twice to a worker results in only one effective change
downstream (proving the idempotency built into Milestone 1's endpoints
actually protects against worker-level redelivery).

At this point nothing orchestrates the workers into a saga yet — that's
Milestone 4. For now, wire Workers.Inventory to also consume directly
from the order-placed-trigger Service Bus queue (Milestone 0) just so you
can prove the pipeline moves an order from Pending to InventoryReserved
end to end — deliberately the Service Bus queue, not the Event Grid
topic, since this is a temporary stand-in for the saga's own reliable
trigger, not a notification. This wiring will be replaced by the saga in
the next milestone (the saga will consume order-placed-trigger instead),
note that clearly in a TODO comment. Give each worker its own Dockerfile
(repo root build context) and add all four to docker-compose.

Confirm placing an order visibly progresses its status via GET
/v1/orders/{id} without any manual intervention.
```

**Stop here and verify:** placing an order results in visible async processing and a status change, observable in Seq/logs. `./build-all.sh` still green.

---

## Milestone 4 — Order Fulfillment saga (Durable Functions orchestration)

### Prompt for Claude Code

```
Refer to docs/architecture.md — "workflow orchestration" row — and
docs/coding-standards.md throughout, including its requirement for an
automated compensation test (see below) rather than only a manual check.

Implement services/order-fulfillment-orchestrator (OrderFulfillment.sln)
as an Azure Functions isolated worker project using the Durable Task
extension, running locally via Azurite (add Azurite to docker-compose —
it's required for the Durable Functions storage backend when running
outside real Azure). Add project references to Integration.EventBus,
Orders.Contracts, Inventory.Contracts, Shipping.Contracts,
FakePaymentGateway.Contracts, and FakeShippingCarrier.Contracts per the
pattern in docs/coding-standards.md — every HTTP call the saga's
activities make should be strongly typed against these Contracts DTOs,
not hand-rolled JSON.

Build an orchestrator function OrderFulfillmentOrchestrator that:
1. Is triggered by OrderPlaced via the order-placed-trigger Service Bus
   queue (Milestone 0) — deliberately the reliable Service Bus signal, not
   the Event Grid "order-events" topic, which stays reserved for the
   notifications/analytics fan-out per docs/architecture.md section 2.
   Remove Milestone 3's temporary Workers.Inventory consumer from that
   same queue now that the saga owns it — a queue has one effective
   consumer at a time in this design, and that's now the saga.
2. Calls activity functions in sequence: ReserveInventory -> ChargePayment
   -> ArrangeShipping -> CompleteOrder, each activity calling the
   respective Enterprise Systems API via its Contracts DTOs (reuse the
   HTTP client logic from the Milestone 3 workers where sensible, or call
   the workers' queues — your call, document it).
3. Implements compensation: if ChargePayment fails, call the Inventory
   release-reservation endpoint; if ArrangeShipping fails, call the
   payment refund endpoint AND the inventory release endpoint. Use
   Durable Functions' standard saga/compensation pattern (try/catch
   around each activity call, explicit compensating activity calls in the
   catch blocks).
4. Updates the Order's status in Orders.Api's database at each step
   (Pending -> InventoryReserved -> PaymentCharged -> Shipped ->
   Completed, or -> Failed/Compensated) by calling back into Orders.Api
   (add whatever internal status-update endpoint it needs, returning
   OrderResponse from Orders.Contracts).

Remove the temporary direct wiring from Milestone 3 (Workers.Inventory
consuming order-placed-trigger directly) now that the saga owns
orchestration — Workers.* should now be invoked BY the saga's activities
rather than independently racing to process the same event. Update
docs/architecture.md if the final invocation mechanism (HTTP vs queue)
differs from the plan.
Give the orchestrator its own Dockerfile (repo root build context) and add
it to docker-compose.

Write an automated integration test (per docs/coding-standards.md) in
tests/OrderFulfillment.Tests that forces FakePaymentGateway to decline
(amount > 5000) and asserts the inventory reservation is released and the
order ends in a Failed/Compensated status — this replaces manually
eyeballing the compensation path. Also confirm the happy path completes
end to end by placing a normal order.
```

**Stop here and verify:** both the happy path and one compensation path work end to end, visible in Durable Functions' built-in status/history. `./build-all.sh` still green.

---

## Milestone 5 — Experience layer (Storefront)

### Prompt for Claude Code

```
Refer to docs/architecture.md — Experience layer section. Also follow
docs/coding-standards.md for the API calls this app makes (handle
ProblemDetails error responses gracefully in the UI) and add tests where
practical (controller/unit tests; full UI automation is optional for this
milestone).

Build services/storefront-web (Storefront.sln) as an ASP.NET Core MVC app.
Add project references to Orders.Contracts and Inventory.Contracts per
docs/coding-standards.md — every call this app makes to Orders.Api or
Inventory.Api is strongly typed against those DTOs rather than hand-rolled
request/response shapes:

- Product listing page (calls Inventory.Api's GET /v1/products, rendering
  ProductResponse from Inventory.Contracts).
- A simple session/TempData-based cart (no need for a real cart database
  for this sample).
- Checkout page posting a CreateOrderRequest (from Orders.Contracts) to
  Orders.Api's POST /v1/orders.
- Order status page polling GET /v1/orders/{id} (simple periodic fetch is
  fine, no need for SignalR/real-time for this sample unless you want to
  showcase it as a stretch).
- Use Vue.js 3 via CDN (<script src="https://unpkg.com/vue@3/dist/vue.global.js">)
  for the interactive bits (cart quantity updates, checkout form, status
  polling) mounted inside specific Razor view sections — no build
  tooling, no SPA framework, keep it simple per the sample's scope. Style
  with Bootstrap 5 via CDN as well.
- Add ASP.NET Core Identity for a minimal login (local dev only — note in
  docs/architecture.md that a real Azure deployment would swap this for
  Entra ID).

Give it its own Dockerfile (repo root build context) and add it to
docker-compose. Confirm a full manual click-through works: browse
products -> add to cart -> checkout -> watch order status progress through
the saga to Completed.
```

**Stop here and verify:** full click-through works end to end through the UI. `./build-all.sh` still green.

---

## Milestone 6 — Observability wiring

### Prompt for Claude Code

```
Refer to docs/architecture.md — Observability & Governance section. Also
follow docs/coding-standards.md — the health check endpoints added back
in Milestone 1 should now also emit useful telemetry, not just a 200 OK.

In services/shared-building-blocks, implement BuildingBlocks.Observability
(add it to BuildingBlocks.sln if not already scaffolded) as a small
extension-method library that wires up OpenTelemetry (tracing + metrics)
consistently — every host project (every `.Api`, every `Workers.*`,
`Storefront.Web`, and the orchestrator) adds a project reference to it
(same pattern as Integration.EventBus in Milestone 2) and calls one setup
method from Program.cs, rather than each service configuring OpenTelemetry
from scratch. Export via OTLP to the aspire-dashboard container from
Milestone 0. Ensure trace context propagates across HTTP calls and Service
Bus messages (use the OpenTelemetry instrumentation packages for
ASP.NET Core, HttpClient, and Azure.Messaging.ServiceBus / MassTransit —
these support W3C trace context propagation through message headers). Do
the same for the Event Grid leg (CloudEvents carries a `traceparent`
extension attribute) on a best-effort basis — if the emulator or SDK
doesn't propagate it cleanly, that's fine to note as a known limitation in
docs/architecture.md rather than something to fight; the notifications/
analytics path is not part of the critical trace below.

Confirm: placing one order through the Storefront produces a SINGLE
connected trace in the Aspire Dashboard spanning Storefront.Web ->
Orders.Api -> Service Bus -> the saga's activities -> each Enterprise
Systems API call. Take a screenshot or export of this trace and include
it in docs/architecture.md as proof the "traceability" box in the
original diagram is real, not aspirational.

Also confirm every service's Serilog output is visible and searchable by
OrderId in Seq.
```

**Stop here and verify:** one end-to-end trace visible in the Aspire Dashboard; logs correlated by order id in Seq. `./build-all.sh` still green.

---

## Milestone 7 — Governance polish (feature flags, gateway, docs)

### Prompt for Claude Code

```
Refer to docs/architecture.md — "operational controls" and "security" rows
— and docs/coding-standards.md's security-hardening section — this
milestone is where the local API-key/client-credentials service-to-service
auth called for there should be verified as actually enforced (add a test
that an unauthenticated internal call is rejected).

1. Add Microsoft.FeatureManagement to Orders.Api, feature-flag the
   fraud-check rule from Milestone 3 (toggle via appsettings.json, note
   this would come from Azure App Configuration in a real deployment).

2. Create a new service, services/api-gateway (Gateway.sln), following the
   same one-solution-per-service pattern from Milestone 0 (its own
   src/Gateway project, tests/Gateway.Tests project, Dockerfile with
   repo-root build context — no Contracts project of its own, since a
   gateway has no domain or wire format of its own, just routes). Build it
   as a lightweight API gateway in front of Orders.Api using YARP (the
   open-source .NET reverse proxy), demonstrating rate limiting and
   routing as a local stand-in for what Azure API Management would do in
   production. Add it to docker-compose. Document this swap explicitly in
   docs/architecture.md.

3. Write a short set of Architecture Decision Records under /docs/adr/
   (one file per decision, standard ADR template) covering: why one
   solution per service instead of a single root solution, why Domain and
   Contracts are split into separate projects and Domain is never shared
   across services, why shared code (Integration.EventBus and Contracts
   projects) uses monorepo project references instead of a NuGet feed, why
   both Event Grid and Service Bus were chosen and specifically what each
   owns (Event Grid: notifications/analytics fan-out; Service Bus: the
   saga trigger and command queues), why a community Event Grid emulator
   (workleap/wl-eventgrid-emulator) was adopted for local dev and what its
   known fidelity caveats are (no webhook-validation handshake emulated,
   retry behavior not guaranteed identical to real Event Grid), why the
   transactional-outbox guarantee needed two independent mechanisms
   (MassTransit's EF Core outbox for Service Bus, a hand-rolled EF-backed
   outbox + dispatcher for Event Grid) rather than one covering both, why
   YARP stands in for APIM locally, why idempotency is handled at the
   receiving API (Idempotency-Key/OrderId) rather than with a separate
   consumer-side dedup store, why EF migrations run at startup in this
   sample vs. how a real deployment would run them as a separate step, and
   why Durable Functions was chosen for orchestration over Elsa Workflows,
   and the Service Bus emulator's actual constraints confirmed by testing:
   no real management/administration API on any port (`ServiceBusAdministrationClient`
   calls never get real answers back, even correctly configured), so every
   queue a consumer binds to must be pre-declared in `Config.json` — but
   MassTransit's send and receive paths both work against it unmodified
   once queues exist and entity-TTL defaults are lowered under the
   emulator's 1-hour ceiling, via the custom-clients `Host(...)` overload
   in `ServiceBusEmulatorSupport` — see docs/architecture.md section 2a.

4. Write a top-level README.md (if not already thorough from Milestone 0)
   that a .NET architect could read in 5 minutes to understand: what this
   demonstrates, the one-solution-per-service layout and the Domain/
   Contracts/Infrastructure/Api split, how to run it (docker compose up +
   which URLs to visit, ./build-all.sh to build/test everything), and a
   link to docs/architecture.md and the ADRs.

Commit and push everything to GitHub.
```

---

## Notes for you (not for Claude Code)

- I picked .NET 10 as requested. Confirm your Claude Code environment has the .NET 10 SDK installed before Milestone 0 — if not, that's a one-line ask to Claude Code too ("install the .NET 10 SDK first").
- The Service Bus emulator + its SQL Edge companion container is the fiddliest infra piece here — if Claude Code struggles with the exact docker-compose incantation, Microsoft's own emulator quickstart doc has the reference compose file to copy from. **Two concrete failure modes hit in practice, worth watching for if a milestone ever needs to touch this again:**

  **Failure mode 1 — SQL credentials:** Claude Code initially wired the emulator's environment block with `SQL_USERNAME`/`SQL_PASSWORD`, which aren't real emulator env vars — the emulator only ever authenticates to its SQL Edge companion as `sa`, via `SQL_SERVER` (the companion container's service name, e.g. `servicebus-emulator-db`) and `MSSQL_SA_PASSWORD` (matching the value set on the SQL Edge container itself), alongside `ACCEPT_EULA=Y`. With the wrong var names, the emulator's SQL health check fails repeatedly with `Login failed for user 'sa'` (error 18456) against a companion container that's otherwise perfectly reachable, then the emulator logs "Unrecoverable action: SQL Health Check failed" and exits (`139`) — and anything waiting on MassTransit's `IBusControl` to report the bus started (e.g. a readiness health check, or an integration test) hangs indefinitely rather than failing fast, since it's waiting on a broker that never came up. A second, distinct cause of that same kind of hang turned up later: a misplaced `Config.json` mount, meaning the emulator wasn't reading the queue definitions Claude Code thought it was. If this symptom (bus never starts, nothing times out) recurs, check both: the emulator's env var names against Microsoft's reference compose file, and that `Config.json` is actually mounted where the emulator expects it.

  **Failure mode 2 (investigated, resolved) — Service Bus emulator has no real management API, but it doesn't matter.** Confirmed by direct probe: `ServiceBusAdministrationClient` calls against the emulator, on any port, never get real answers back — port 5300 returns the same generic Atom "Publicly Listed Services" feed regardless of path or how the client is configured. An earlier theory that a correctly-configured `ServiceBusAdministrationClient` (via MassTransit's custom-clients `Host(uri, ServiceBusClient, ServiceBusAdministrationClient)` overload) would reach a working management plane on port 5300 was tested and disproven. What *is* confirmed working: MassTransit's send and receive paths both function normally against the emulator — including normal receive-endpoint topology verification, no workaround needed — as long as every queue a consumer binds to already exists in `Config.json` (nothing can be auto-provisioned, since the admin client never gets a usable answer) and MassTransit's entity-TTL defaults are lowered below the emulator's 1-hour ceiling. Both live in the shared `ServiceBusEmulatorSupport` helper. See docs/architecture.md section 2a for the full investigation.
- The Event Grid emulator (`workleap/eventgridemulator`) is a small, unofficial, community-maintained project (~20 stars at last check) — worth a quick look at its GitHub repo before Milestone 0 to confirm it's still active and the image tag/config format hasn't changed since these instructions were written. If it ever becomes unmaintained or breaks, the documented fallback is the original workaround (Service Bus topic standing in for Event Grid's fan-out locally, swapped for real Event Grid only in an Azure deployment) — worth keeping that alternative in mind, or in the ADR, even though the emulator is the better choice today.
- This layout is noticeably heavier than a minimal sample: 13 solutions and ~35 projects by the end, vs. what could have been a dozen projects in one solution. That's the direct cost of "match real world as close as possible" plus splitting Domain from Contracts everywhere — it's genuinely what a real enterprise .NET microservices repo looks like, at the price of more up-front scaffolding and more "which solution do I open" friction day to day. `build-all.sh` and the per-service Dockerfiles are what keep the whole thing buildable/runnable as a system despite the sprawl.
- Nothing here provisions real Azure resources — that was intentionally deferred as a "Phase 2" in the architecture doc, since you chose local-first. Say the word if you want a Milestone 8 added later for Bicep + a real Azure deployment — that would be a further step toward "matches real world," and worth doing once the local build is solid.
- **Still an open, unresolved gap, not something I've quietly fixed:** there is no CI pipeline. You explicitly declined this earlier when I offered it as one of four best-practice areas, which was the right call at the time — but now that the goal is "an article people will scrutinize," a public reference repo with zero automated build/test on push is one of the more likely things to draw a comment. Worth reconsidering; see the companion gap-review doc for the full writeup.