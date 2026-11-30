---
status: accepted
date: 2026-10-03
---

# 0011. Compensation leaves a tombstone; forward commands expire with their step

## Context and Problem Statement

Retrying a step that already happened was safe (ADR [0006](0006-idempotent-receivers.md)). But a forward command that had **not** run yet when the saga compensated (stuck in delayed redelivery, or dead-lettered and resubmitted later) still acted afterwards: it reserved stock, charged a card, or booked a shipment for an order that was already `Compensated`.

## Considered Options

- Rely on timeouts longer than any retry window, and tell operators not to resubmit.
- Make every compensation leave a durable record that refuses later work (a tombstone), and give forward commands a time-to-live as a second guard.

## Decision Outcome

Chosen option: **tombstones, with a TTL as a second guard.**

- Each compensation is keyed by OrderId and, when nothing exists yet, records a terminal record: a `Cancelled` reservation (Inventory.Api), a `Voided` charge (FakePaymentGateway), a cancelled shipment with `IsTombstone` (Shipping.Api), a `Cancelled` carrier booking. A later create for the order returns that record instead of acting; workers reply `AlreadyCompensated`.
- Races between a create and a compensation resolve to one winner through the unique index on OrderId (the in-memory fakes use a per-order record and a lock).
- `CancelShipment` was added as a compensation after a shipping failure or timeout.
- Forward commands carry a `TimeToLive` equal to their step's reply timeout, and the envelope's `expirationTime`, so MassTransit's delayed-redelivery copies keep the expiry; the command queues dead-letter expired messages. Compensations never expire. The tombstone is the guarantee; the TTL only stops obviously stale work.

### Consequences

- Good, because resubmitting any saga command from the DLQ is safe by construction, proven end to end by `StaleCommandEndToEndTests` (a held-back `ChargePayment` and `ReserveInventory` resubmitted after compensation charge and reserve nothing).
- Bad, because every Enterprise Systems API carries tombstone logic and its tests, both orderings and a concurrent run.
- Bad, because an order can't be retried under the same OrderId once compensated; it needs a new order.

## More Information

- [architecture.md](../architecture.md) §14 part 1, §2a (the TTL probe), §10 (Milestone 4b check, runbook step 2), §12 (risk 1 closed).
- Commits `67c2a4f` Milestone 4b part 1, `070f4e4` Milestone 4b part 3.
