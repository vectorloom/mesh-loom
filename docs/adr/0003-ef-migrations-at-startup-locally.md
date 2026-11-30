---
status: accepted
date: 2026-09-16
---

# 0003. EF Core migrations applied at startup locally, a separate step in a real deployment

## Context and Problem Statement

Inventory.Api, Shipping.Api, Orders.Api and the Storefront's Identity store each own a SQL Server database with EF Core migrations. Someone has to apply them. Locally the stack should come up with one `docker compose up`; in a real deployment several replicas start at once.

## Considered Options

- `Database.MigrateAsync()` at startup, always.
- `MigrateAsync()` at startup in Development only; a real deployment runs migrations as a separate one-off step (an EF Core migration bundle or an init job) before rolling out new instances.
- A separate migration step everywhere, locally included.

## Decision Outcome

Chosen option: **migrate at startup in Development; a separate step in a real deployment.** Every data-owning service calls `MigrateAsync()` only when `IsDevelopment()`; compose runs them as Development. Migrations are created with `--project <Infrastructure> --startup-project <Api>` and committed.

### Consequences

- Good, because a fresh clone runs with `docker compose up`, and new migrations (`AddOrderCreatedByClientId`, `AddIdempotencyKeys`, ...) apply on the next start.
- Good, because the production path avoids scaled-out replicas racing to apply the same migration.
- Bad, because the two paths differ: the deployment step is documented, not built (there is no Bicep or pipeline in this repo yet).
- Bad, because an irreversible migration applies the moment the container starts. The SQL Server CU upgrade (a different mechanism, same lesson) migrated the local volume one way (ADR [0027](0027-pin-every-image-and-cdn-asset.md)).

## More Information

- [coding-standards.md](../coding-standards.md), "Migration strategy"; [architecture.md](../architecture.md) §6, §15 part 2 (`InitialIdentity` at startup), §18 part 1.
- Commits `097e60f` Milestone 1, `1ce0c0c` Milestone 2.
