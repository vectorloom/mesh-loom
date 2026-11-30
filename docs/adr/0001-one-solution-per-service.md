---
status: accepted
date: 2026-09-16
---

# 0001. One solution per service, a private Domain, shared Contracts by project reference

## Context and Problem Statement

The sample has thirteen independently deployable services (fourteen with the gateway) and wants each to be opened, built, tested and deployed on its own, the way a real microservices codebase is. Services also have to call each other with typed DTOs. How should the code be split into solutions and projects, what may cross a service boundary, and how does shared code reach its consumers?

## Considered Options

- One root solution with every project.
- One solution per service; within a data-owning service, separate `Domain` (entities, EF Core configuration) and `Contracts` (wire DTOs) projects; consumers take Contracts and shared libraries by **project reference** in the monorepo.
- The same split, but shared code and Contracts published to a NuGet feed and consumed as packages.

## Decision Outcome

Chosen option: **one solution per service, Domain private, Contracts shared, by project reference.**

- `services/<service>/<Name>.slnx`, `src/` and `tests/`; `build-all.sh` builds every `services/*/*.slnx` it finds, and CI runs that script.
- `X.Domain` is never referenced by another service: sharing it would couple services to one schema, the same anti-pattern as a shared database without a contract. `X.Contracts` is the deliberate boundary, like depending on a client SDK for an external API (Orders.Api references `Inventory.Contracts` to price orders; the Storefront references both Contracts projects).
- A NuGet feed was not set up: in one repository a project reference is simpler and a breaking change shows up as a compile error at once.

### Consequences

- Good, because each service builds and tests in isolation, and the boundary between "my model" and "my wire format" is visible in the project graph.
- Good, because a Contracts change and its consumers move in one commit; the additive-only rule for events and contracts still applies.
- Bad, because a project reference doesn't version anything: a consumer always builds against the current Contracts. A real multi-repo setup would publish versioned Contracts packages to a feed.
- Bad, because thirteen solutions repeat some setup (each Dockerfile copies the projects it needs), and `build-all.sh` rather than an IDE is the one place that builds everything.

## More Information

- [architecture.md](../architecture.md) §3 (repo layout) and §5 (decisions made); [coding-standards.md](../coding-standards.md), "Repo & solution layout".
- Commits `6973338` Milestone 0: repo scaffold, 13 per-service solutions; `fa45424` Milestone 6b part 2 (Orders.Api referencing `Inventory.Contracts`).
