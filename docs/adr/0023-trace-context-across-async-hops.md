---
status: accepted
date: 2026-10-05
---

# 0023. Trace context across the asynchronous hops: the native Diagnostic-Id, and a TraceParent column on the Event Grid outbox

## Context and Problem Statement

One order crosses HTTP, an EF outbox, Service Bus (MassTransit on one side, a Functions trigger and a hand-written envelope on the other), Durable Functions and the Event Grid outbox. HTTP carries `traceparent` by itself; the other hops each had to be checked, not assumed.

## Considered Options

- Put `traceparent` in the MassTransit envelope's headers or as an application property.
- Use what each library actually reads, found by probing: for Service Bus, the native `Diagnostic-Id` application property.
- For Event Grid: no trace (a background dispatcher), or capture the request's trace with the outbox row and send it as the CloudEvents `traceparent` extension.

## Decision Outcome

Chosen option: **the carriers each library really reads**, each pinned by a guard test.

- MassTransit 8 writes the send span's id to `Diagnostic-Id` and `MT-Activity-Id` **application properties**, and on receive continues only from those; context in the envelope's `headers` alone, or a `traceparent` property, is ignored. The Functions Service Bus trigger restores `Diagnostic-Id` by itself. So `MassTransitEnvelope.Create` writes both properties from the activity's producer span; the starter and the relay add a consumer span only when no host has already done so.
- Durable Functions' Distributed Tracing V2 (`host.json`) parents the orchestration under the trigger, and activities under the orchestration. The orchestrator function itself touches no `Activity` (it replays).
- MassTransit's EF outbox keeps the request's trace on its own. The Event Grid outbox row gets a `TraceParent` column, filled from `Activity.Current` when written; the dispatcher's publish span uses it as parent and sets the CloudEvent's `traceparent` extension, which the emulator keeps on pull and push. That leg is reported by the E2E, never failed on: the dispatcher sends from a background loop and the emulator loses events on a restart.

### Consequences

- Good, because one order is one trace through every hop, proven by the E2E against Seq, and a dead-lettered message's `Diagnostic-Id` leads straight to its trace (DLQ runbook step 0).
- Bad, because the envelope helper must track what MassTransit writes; `MassTransitEnvelopeCompatibilityTests` run against a real bus to catch drift.

## More Information

- [architecture.md](../architecture.md) §2d (the carrier findings), §16 part 3 (the hop table), part 5.
- Commits `b121791` Milestone 6 part 1, `d54300d` Milestone 6 part 3.
