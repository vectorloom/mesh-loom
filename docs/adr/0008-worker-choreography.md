---
status: superseded by [0009](0009-orchestration-over-messaging.md)
date: 2026-09-30
---

# 0008. Worker choreography: each worker sets the status and sends the next command

## Context and Problem Statement

Milestone 3 needed the order to move through reserve, charge and ship with no manual step, before the saga existed. Milestone 2 had fanned `OrderPlaced` out to all three command queues at once, which would let payment and shipping run before stock was reserved.

## Considered Options

- Keep the fan-out to every queue.
- Choreography: `OrderPlaced` goes only to `order-placed-trigger`; each worker does its step, updates the order's status on Orders.Api, and sends the next worker an explicit command (Inventory → `payment-queue` → `shipping-queue`).

## Decision Outcome

Chosen option: **choreography**, as a stepping stone. `DefaultServiceBusEventRouter` sends `OrderPlaced` only to `order-placed-trigger` (Milestone 3a), Workers.Inventory sends `ChargePayment`, Workers.Payment sends `ArrangeShipment`, and each `PUT`s the status. The code carried `TODO(Milestone 4)` where compensation was missing.

### Consequences

- Good, because the order visibly progressed end to end (`Pending` → `Shipped` in about 3 s) with idempotent steps and real dead-lettering.
- Bad, because nothing owned the whole: a declined payment failed the order **but left its stock reserved**, since no component knew a reservation existed to undo. That, plus no `Completed` status and no way to release a reviewed order, was the documented gap.

**Superseded** in Milestone 4 by orchestration over messaging (ADR [0009](0009-orchestration-over-messaging.md)): workers no longer call Orders.Api or send each other commands.

## More Information

- [architecture.md](../architecture.md) §1a ("Before (Milestone 3): choreography"), §8 ("Routing change"), §10 (Milestone 3d check, "Declined: Failed, and the reservation stays held"), §12 ("Deferred to Milestone 4").
- Commits `0531445` Milestone 3a, `f860c93` Milestone 3c, `ea46bbe` and `fc12903` Milestone 3d.
