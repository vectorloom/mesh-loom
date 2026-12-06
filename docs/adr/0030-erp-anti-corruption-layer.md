---
status: accepted
date: 2026-12-05
---

# 0030. Completed orders reach the ERP through a fire-and-forget command and an anti-corruption layer

## Context and Problem Statement

`LegacyErp.Adapter` stands for an ERP we don't own: an old-style flat record (`ORDR_ID`, `CUST_NM`, `TOT_AMT`, `ORDR_DT`, `STAT_CD`) appended to a JSON-lines file. Until Milestone 7b nothing called it. The diagram's Transformation box was empty. The ERP is a **record of completed business**, not part of fulfilling an order. So the questions were when an order should reach it, who maps our order into the ERP's shape, and what an ERP outage may do to an order.

## Considered Options

- **A fire-and-forget command from the saga after `Completed`.** The saga sends `SubmitOrderToErp` to a new `erp-queue` once the order is `Completed` and waits for nothing. A new worker, `Workers.Erp`, maps it and calls the adapter.
- **A saga step with a reply.** Like the other steps: send, await the ERP worker's reply, and only then finish.
- **An Event Grid subscriber.** A subscriber on the `order-events` topic, beside notifications and analytics, records each order in the ERP.

## Decision Outcome

Chosen option: **a fire-and-forget command after `Completed`, mapped by our own worker.**

- **Only `Completed` orders reach the ERP.** The send is the saga's last action, after the `Completed` status update has succeeded. A `Failed` or `Compensated` order never sends it, and neither does a `Completed` update that Orders.Api refused.
- **The ERP can never delay, fail or compensate an order.** The saga awaits nothing after the send. If the send still fails after the activity's retries, the saga logs the alertable `ErpSubmissionNotSent` (4211) and finishes normally. An ERP outage leaves the command in `erp-queue`: retries, then delayed redelivery (30 s, 2 min, 5 min), then the dead-letter queue with `MessageDeadLettered`. The order stays `Completed` throughout. The sender sets no time-to-live, because the record should eventually land.
- **The anti-corruption layer is ours, not the ERP's.** `Workers.Erp` maps our clean contract to the adapter's record in one class, `ErpOrderRecordMapper`, with one test per field and format rule. The adapter stands for a system we don't own, so it isn't taught our contract. Nothing of the ERP's naming leaks back into `Integration.EventBus`.
- **Idempotent by OrderId at both ends.** The command's CommandId is deterministic. The adapter replays an identical record with a 200 and refuses a different record under the same `ORDR_ID` with a 409, never overwriting. A 409 means our mapping changed or the data diverged. That is non-transient, so the worker dead-letters it at once, without retries, for a person to look at.
- **Data-minimized, like the Event Grid payload.** The command carries the order id, customer id, recipient name, total, order and completion times and lines. It has no payment token and no shipping address: the ERP's record has no use for either. Its `ToString()` leaves out the name.

Why not a saga step with a reply: the ERP would become part of fulfilling the order. An ERP outage would either hold orders open, waiting on a system that doesn't affect the customer, or time out and compensate orders that had already shipped. Neither is acceptable for a record-keeping system.

Why not an Event Grid subscriber: Event Grid announces `OrderPlaced`. The ERP would receive orders that later fail or are compensated, and it would need a second event, or its own state machine, to learn the outcome. The notification payload is minimized (no name, no lines), so the subscriber would have to read the order back from Orders.Api for every record. The emulator also loses events on a restart (ADR [0026](0026-event-grid-emulator-as-tested.md)), while a Service Bus queue keeps them.

### Orchestration versioning

This is the first change to the saga's shape since Milestone 4b. Appending an activity **after the last awaited step** is replay-safe for in-flight instances. Their history so far is unchanged: every activity, timer and event the new code schedules up to `Completed` is the same, in the same order. When they reach the end they simply call the new activity. Instances that had already finished never replay. `PreErpHistoryReplayTests` proves it with the Durable worker's own replay engine (`GrpcOrchestrationRunner`, what the isolated Functions worker runs). It replays a real pre-7b history, recorded from the compose stack and cut before the result of the `Completed` status update, against the new code. The new code replays it without a non-determinism failure, schedules `SendSubmitOrderToErp`, and then completes. A control test shows the same machinery fails a history the code doesn't match. A pre-7b input has no order date or unit prices. Both are nullable, and the saga's own start time stands in for the order date. Inserting a step **between** existing ones would not have been safe this way; it would need a versioned orchestrator.

### Consequences

- Good, because nothing about fulfilment changed: the same orders end in the same states whatever the ERP does, as shown by an E2E with the adapter stopped.
- Good, because the mapping is explicit, tested rule by rule, and documented as a table (architecture.md §20). The ERP's quirks stay on its side of one class.
- Bad, because the ERP's record is **eventual, not guaranteed before completion**: an order can be `Completed` while the ERP doesn't know it yet, or ever. A DLQ entry (or `ErpSubmissionNotSent`) is the only failure signal. Recovery is the DLQ runbook's step 6, by hand.
- Bad, because the ERP's record is one-way and has no status updates: a refund after completion (not something this system does today) would need a new command and a new record type.
- Neutral: `erp-queue` keeps the command queues' 55-minute default TTL with dead-lettering on expiry. An unconsumed command is moved to the DLQ, not lost, and is resubmitted, unlike an expired forward command (ADR [0011](0011-compensation-tombstones-and-command-ttl.md)).

## More Information

- [architecture.md](../architecture.md) §20 (as built: the mapping table, failure semantics, versioning, the gate), §1 (Transformation, Legacy platforms), §1a (the `erp-queue` leg), §10 (DLQ runbook step 6), §12 (the ERP item closed).
- Builds on ADR [0009](0009-orchestration-over-messaging.md) (the saga orchestrates workers over messaging), [0006](0006-idempotent-receivers.md) (idempotent receivers, deterministic CommandIds) and [0007](0007-native-dead-lettering-and-delayed-redelivery.md) (dead-lettering and delayed redelivery).
- Commits `ed4b1a8` Milestone 7b part 1, `bc5f71f` part 2, `00b1f6d` part 3.
