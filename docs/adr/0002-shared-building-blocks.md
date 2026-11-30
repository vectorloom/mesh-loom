---
status: accepted
date: 2026-09-30
---

# 0002. Shared building blocks for code no single service owns, and rules as plain code

## Context and Problem Statement

Some code is needed by many services and owned by none: the integration-event bus, Service Bus and worker plumbing, service-to-service authentication, observability, and the fraud rule. Copying it per service drifts; putting it in one service's project couples the others to that service. Where does it live, how many projects, and does the one business rule need a rules engine?

## Considered Options

- Copy the code into each service.
- One `Common` library for everything.
- A `shared-building-blocks` solution of small, focused, non-deployable libraries, each referenced only by the services that need it.
- For the fraud rule: NRules (a Rete-based rules engine) versus a hand-written rule behind an interface.

## Decision Outcome

Chosen option: **focused libraries under `services/shared-building-blocks`**, plus **hand-written rules**.

- `Integration.EventBus` (the `IIntegrationEventBus` abstraction, events, commands, replies), `BuildingBlocks.Messaging` (Service Bus clients and emulator accommodations, the worker pipeline, the resilient downstream HTTP client), `Processing.Rules`, and two added later for a reason each: **`BuildingBlocks.ServiceAuth`** (Milestone 3a: the internal API key is needed on both sides of every worker call and has nothing to do with Service Bus, so it didn't belong in Messaging) and **`BuildingBlocks.Observability`** (Milestone 6: one `AddObservability(serviceName)` call replaced a Serilog block copied into nine hosts).
- The fraud rule is plain C# (`FirstOrderHighValueRule` behind `IFraudCheck`), unit-tested in isolation. One rule doesn't justify a Rete network, a DSL and a session lifecycle; NRules is the upgrade path if the rule set grows, and its unused package versions were removed in Milestone 6.

### Consequences

- Good, because each service pulls in only what it uses, and a fix lands once.
- Good, because the rule is an `if` anyone can read and test.
- Bad, because transitive dependencies still travel: services that use only the HTTP pipeline from `BuildingBlocks.Messaging` also get MassTransit and the Service Bus SDK (the Storefront and Workers.Notification carry them unused).
- Bad, because a shared library is a coupling point: a change to `BuildingBlocks.Messaging` rebuilds and retests most of the repo.

## More Information

- [architecture.md](../architecture.md) §3, §8 (ServiceAuth, "a fifth shared project, deliberately"), §9 part 2 (the rule, "no NRules"), §11 part 1 (shared worker plumbing), §16 part 2 (the observability building block).
- Commits `0531445` Milestone 3a, `eda553e` Milestone 3b part 2, `410cc41` Milestone 3d part 1, `f4b8340` Milestone 6 part 2, `761897d` (NRules versions removed).
