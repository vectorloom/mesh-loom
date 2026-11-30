---
status: accepted
date: 2026-10-01
---

# 0004. Service Bus queues for work, an Event Grid namespace topic for notifications, minimized payloads

## Context and Problem Statement

A placed order has two kinds of consequence. Work that must happen exactly once per order, in order, and survive outages (reserve, charge, ship). And notifications that something happened, for any number of independent subscribers (a customer notification, analytics), where adding a subscriber must not touch the work path. Which Azure messaging service carries which, and in what shape?

## Considered Options

- Service Bus for everything (topics for the fan-out).
- Service Bus queues for work; Event Grid for the fan-out:
  - a basic **custom topic** (EventGridEvent or CloudEvents, push only), or
  - a **namespace topic** (CloudEvents 1.0, pull and push).
- The Event Grid payload: the full `OrderPlaced`, or a separate notification contract.

## Decision Outcome

Chosen option: **Service Bus queues own the work; one Event Grid namespace topic, `order-events`, owns the notifications, with a data-minimized payload.**

- Service Bus: `order-placed-trigger`, the three command queues and `fulfillment-replies`, all queues (topics hang on the emulator, ADR [0025](0025-service-bus-emulator-as-tested.md)).
- Event Grid: a **namespace** topic, because **pull delivery exists only on namespace topics** (basic custom topics are push-only), and Workers.Notification pulls. Namespace topics take only CloudEvents 1.0. Analytics is a push subscription that goes to **Event Hubs in Azure** (the push destination Microsoft Learn documents for namespace topics without a preview caveat); locally an echo container stands in. Webhook push for namespaces exists only through a preview API version (checked 2026-10-01), so it wasn't used. Until Milestone 3e this was a custom topic with a pull subscription, which worked in the emulator but couldn't be built in Azure.
- The CloudEvent carries `OrderPlacedNotificationV1` (OrderId, CustomerId, TotalAmount, ItemCount, RequiresReview, OccurredAtUtc) with a versioned type, `MeshLoom.Orders.OrderPlaced.v1`. The payment token and the address stay on Service Bus, where the workers need them; the Event Grid outbox row never holds them either.

### Consequences

- Good, because a new subscriber is an Event Grid subscription, invisible to the saga and the workers.
- Good, because the same SDK code (`EventGridSenderClient`, `EventGridReceiverClient`, GA) runs against the emulator and Azure; only the endpoint changes.
- Good, because the notification side can't leak the token or the address: tests check the payload, the outbox row and the delivered CloudEvents.
- Bad, because there are two brokers to run and reason about, and two outboxes to keep them consistent (ADR [0005](0005-two-independent-outboxes.md)).
- Bad, because the local Event Grid is a community emulator with real differences from Azure (ADR [0026](0026-event-grid-emulator-as-tested.md)).

## More Information

- [architecture.md](../architecture.md) §1 ("Why both Event Grid and Service Bus"), §2 (the namespace topic, the CloudEvent, data minimization), §2b (the Microsoft Learn re-check), §12.
- Commits `1ce0c0c` Milestone 2, `404c81e` and `4bec75c` Milestone 3e parts 2 and 3, `564607a` Milestone 3e part 4.
