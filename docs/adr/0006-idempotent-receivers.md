---
status: accepted
date: 2026-10-01
---

# 0006. Idempotency at the receiving API, commands that carry their data, deterministic CommandIds

## Context and Problem Statement

Service Bus is at-least-once: every consumer eventually sees a duplicate (a redelivery after a lost lock, a delayed redelivery, a resubmitted dead letter). The workers call APIs that reserve stock, charge a card and book a shipment. Where is a duplicate stopped, and what does a command need to carry so it can be replayed safely?

## Considered Options

- Deduplicate in each consumer (an inbox table per worker).
- Make every state-changing Enterprise Systems endpoint idempotent by a natural key (OrderId) or an explicit `Idempotency-Key`, the way Stripe does, and make commands self-contained with ids derived from the order.

## Decision Outcome

Chosen option: **the receiving API is idempotent; commands carry their data forward; CommandIds are deterministic.**

- `POST /v1/reservations` is keyed by OrderId and replays its first outcome (a retried failure included), the charge by `Idempotency-Key` = OrderId, the shipment by OrderId and the carrier booking by the **ShipmentId** (stable across redeliveries, so a redelivery reuses the booking). Refunds use `refund:<ChargeId>`. A same-status update on Orders.Api is a no-op.
- Commands are sent to one named queue, never published, and carry what the step needs, so the worker doesn't call back for it (the payment token is the deliberate exception since Milestone 4b, ADR [0012](0012-payment-token-just-in-time.md)).
- `CommandIds.For<TCommand>(orderId)` is an MD5 of `"<Type>:<OrderId:N>"`, so a re-sent command is an identical copy, and the DLQ runbook can resubmit any message.

### Consequences

- Good, because retries happen at three levels (HTTP, message retry, delayed redelivery) without double effects, and resubmitting a dead letter is safe.
- Good, because the worker pipeline stays stateless; the APIs own their own consistency.
- Bad, because every receiving endpoint has to implement replay correctly, including replaying a *failure* rather than re-checking current stock.
- Bad, because replay alone doesn't stop a command that had not run yet when the saga compensated; that needed tombstones (ADR [0011](0011-compensation-tombstones-and-command-ttl.md)).

## More Information

- [coding-standards.md](../coding-standards.md), "Idempotent consumers"; [architecture.md](../architecture.md) §6, §10 (`ChargePayment`, runbook step 2), §11 parts 2 and 3, §13 part 2 (`CommandIds`).
- Commits `097e60f` Milestone 1, `f860c93` Milestone 3c, `ea46bbe` and `fc12903` Milestone 3d, `fb28962` Milestone 4 part 2.
