---
status: accepted
date: 2026-10-03
---

# 0010. Durable Functions (isolated, .NET 10) on Azurite for the saga

## Context and Problem Statement

The saga (ADR [0009](0009-orchestration-over-messaging.md)) needs durable, replayable orchestration with timers and external events, on the same .NET 10 as everything else, runnable locally in compose, and mapping onto an Azure service. Durable Functions also needs a storage backend.

## Considered Options

- Orchestrator: Azure Durable Functions (isolated worker), or a MassTransit state machine (ADR [0009](0009-orchestration-over-messaging.md)).
- Backend: Azure Storage (Azurite locally), or the **Durable Task Scheduler** (its own emulator image, `mcr.microsoft.com/dts/dts-emulator`, and dashboard).

## Decision Outcome

Chosen option: **Durable Functions, isolated worker, on .NET 10, with Azurite as the backend.**

- Probed before any saga logic: the pinned Functions host image runs the isolated worker on .NET 10 (nothing was downgraded), a probe orchestration completed, Service Bus triggers work against the emulator with a `UseDevelopmentEmulator=true` connection string.
- Azurite (`--loose --skipApiVersionCheck`, a named volume so history survives recreating the container) holds the task hub, named `OrderFulfillment`.
- The Durable Task Scheduler was **not evaluated**: it means a different storage provider extension and, in Azure, a separate resource instead of the storage account a Function App already has. The orchestrator code doesn't depend on the backend, so switching later is configuration.
- MassTransit's Functions integration targets the in-process model and its current releases are commercial (v9), so the orchestrator reads and writes MassTransit's envelope with a small helper of its own (`MassTransitEnvelope`), guarded by compatibility tests against a real bus.

### Consequences

- Good, because the saga's history is inspectable per order (instance id = OrderId) and survives restarts.
- Bad, because local hosting needed accommodations, each pinned by `HostingConfigurationTests`: `WEBSITE_HOSTNAME` for the Durable client, file-based host secrets to read the system key, and an app-lease acquire interval of 10 s, because a killed container doesn't release its lease and the default 5-minute retry left the new one running no orchestration (Milestone 5 finding).
- Bad, because the Functions host itself can't run in `build-all.sh`; its triggers are exercised by the E2E suites against compose.

## More Information

- [architecture.md](../architecture.md) §2c (the probe, hosting findings, the envelope helper, the app lease), §13 part 3.
- Commits `bc07e0d` Milestone 4 part 1, `edaa9a9` Milestone 4 part 3, `def046f` Milestone 5 part 0 (the lease).
