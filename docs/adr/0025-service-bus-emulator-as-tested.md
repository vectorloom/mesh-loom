---
status: accepted
date: 2026-09-30
---

# 0025. The Service Bus emulator, used as tested: send-only on queues, with guard tests for each finding

## Context and Problem Statement

Locally, Azure Service Bus is the official emulator (`servicebus-emulator`, pinned at 2.0.1) on a SQL Server container. MassTransit 8 has no emulator mode (that shipped in the commercial v9). What the emulator does differs from Azure in places, and the early milestones recorded findings that later tests overturned. Design decisions must rest on behavior that was tested, not assumed.

## Considered Options

- Use the emulator as if it were Azure.
- Probe each capability before building on it, design around what fails, and pin every finding with a guard test that fails when an emulator upgrade changes it.

## Decision Outcome

Chosen option: **probe, design around, pin.** As tested on 2.0.1:

- **Queues only, send only.** Topic operations hang (`GetTopicsAsync` didn't answer in 20 s while queue calls took 100 ms); a MassTransit `Fault<T>` publish hung inside a consume and stopped dead-lettering. So the topology is five queues declared in `Config.json`, commands are sent to named queues, and every endpoint sets `PublishFaults = false`.
- **The management API works** (Milestone 3b overturned the Milestone 2 "no management API" record with a round-trip test), but runtime queue creation hung on a compose emulator after about 21 hours of uptime. `Config.json` stays the declared topology anyway; nothing creates queues at runtime.
- **Scheduled messages work; cancelling them doesn't** (`CancelScheduledMessageAsync` returns, the message is still delivered). Delayed redelivery never cancels, so it is unaffected.
- **Per-message TTL and dead-lettering on expiry work**; MassTransit's redelivery keeps an expiry only if the envelope carries `expirationTime`.
- **Its database: `mssql/server`, not `azure-sql-edge`.** Compose ran the emulator on a retired `azure-sql-edge:latest` while Testcontainers used `mssql/server`; both now use the one pinned `mssql/server` image.
- `Config.json` must be mounted at `/ServiceBus_Emulator/ConfigFiles/Config.json`, and the emulator reads `MSSQL_SA_PASSWORD`; either mistake looked like a connectivity hang. MassTransit's entity TTL defaults are lowered below the emulator's 1-hour ceiling.
- **The Durable app lease** (Milestone 5, related): a recreated Functions container waited up to 5 minutes for its task-hub lease; compose sets a 10 s acquire interval.

### Consequences

- Good, because each finding is a guard test (`ServiceBusEmulatorManagementApiTests`, `...SchedulingTests`, `...TtlTests`, `MassTransitEnvelopeCompatibilityTests`, `HostingConfigurationTests`), and an emulator upgrade that changes behavior fails there first.
- Bad, because the local topology (queues only) is narrower than what Azure would allow; topics need re-testing before use.

## More Information

- [architecture.md](../architecture.md) §2a (every finding above), §2c (the lease), §9 part 1.
- Commits `3bb0014` (emulator startup fix), `68881b6` Milestone 3b part 1, `f860c93` Milestone 3c (topic hang), `410cc41` Milestone 3d part 1 (scheduling), `67c2a4f` Milestone 4b part 1 (TTL), `def046f` Milestone 5 part 0 (lease).
