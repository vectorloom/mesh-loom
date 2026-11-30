---
status: accepted
date: 2026-09-21
---

# 0005. Two independent outboxes in one transaction

## Context and Problem Statement

Placing an order writes the order and must announce it on two transports: Service Bus (the saga trigger) and Event Grid (notifications). Writing to the database and then publishing is the dual-write bug: a crash in between loses the event, or publishes one for an order that was never saved. MassTransit has a transactional outbox for Service Bus but no Event Grid transport.

## Considered Options

- Publish after `SaveChangesAsync` (a bare dual write).
- Stretch one outbox mechanism over both transports.
- MassTransit's EF Core outbox for the Service Bus leg, and a small hand-written EF Core outbox table and dispatcher for the Event Grid leg, both written in the same `SaveChangesAsync` as the order.

## Decision Outcome

Chosen option: **two independent outboxes in the same database transaction.**

- `IIntegrationEventBus.PublishAsync` fans out through `CompositeIntegrationEventBus`: `ServiceBusIntegrationEventBus` sends through MassTransit, which captures the send in its EF outbox; `EventGridIntegrationEventBus` writes an `EventGridOutboxMessages` row. Nothing touches the network inside the request.
- MassTransit's delivery service and `EventGridOutboxDispatcher` (a polling `BackgroundService` on the official SDK) deliver afterwards, each on its own. The Event Grid row keeps its `EventId` as the CloudEvent `id`, so a re-send is deduplicable, and since Milestone 6 a `TraceParent` column (ADR [0023](0023-trace-context-across-async-hops.md)).
- A flagged order routes to no Service Bus queue, so only its Event Grid row is written.

### Consequences

- Good, because an order exists exactly when both of its announcements will eventually be sent.
- Good, because each mechanism is simple and scoped to what it delivers to.
- Bad, because there are two dispatchers to operate, with independent lag (the Event Grid poll adds about 2 s to a notification).
- Bad, because both legs are at-least-once, so every receiver must deduplicate (ADR [0006](0006-idempotent-receivers.md)).

## More Information

- [coding-standards.md](../coding-standards.md), "Transactional outbox, not a bare dual write"; [architecture.md](../architecture.md) §2 ("One real design consequence"), §7, §9 part 2.
- Commits `1ce0c0c` Milestone 2, `4bec75c` Milestone 3e part 3.
