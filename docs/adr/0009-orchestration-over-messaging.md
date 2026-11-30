---
status: accepted
date: 2026-10-03
---

# 0009. The fulfillment saga orchestrates the workers over messaging

## Context and Problem Statement

Choreography (ADR [0008](0008-worker-choreography.md)) left no owner for the order's whole story: a decline stranded reserved stock. The saga has to own the sequence, the order's status and the compensations, with a timeout on every step. How does it drive the steps?

## Considered Options

- **(a)** Durable Functions activities call the Enterprise Systems APIs directly over HTTP.
- **(b)** Orchestration over messaging: each step is an activity that sends one command to a worker queue, and the worker's reply comes back on `fulfillment-replies` as an external event.
- **(c)** A MassTransit state machine saga.

## Decision Outcome

Chosen option: **(b), orchestration over messaging**, with Durable Functions as the orchestrator (ADR [0010](0010-durable-functions-on-azurite.md)).

- `StartFulfillment` (triggered by `order-placed-trigger`) schedules `OrderFulfillmentOrchestrator` with **instance id = OrderId**, so at most one saga per order. Each step sends a command (`ReserveInventory`, `ChargePayment`, `ArrangeShipment`) and waits for its reply with a timeout; `RelayFulfillmentReply` raises replies on the instance named by the reply's OrderId.
- Business failure is a reply (insufficient stock, decline, carrier rejection); only technical failure goes through the workers' retries and the DLQ.
- Compensation is keyed by OrderId and idempotent, so the saga can always send it without knowing whether the step happened (a payment timeout refunds as well as releases).
- The workers became task executors: do the step, reply, never touch the status.
- Why not (a): it would make the workers dead code and lose what queues give, absorbing an outage (delayed redelivery, the DLQ and its runbook), idempotent consumers, the dead-letter alert. Why not (c): it keeps everything on one library but drops the Azure Functions/Durable angle this sample exists to show.

### Consequences

- Good, because one place knows the order's story, compensation can't be forgotten, every step has a timeout, and each order has an inspectable history.
- Good, because replies wait on `fulfillment-replies` while the orchestrator is down, and an instance resumes from its history (verified by killing it mid-saga).
- Bad, because each step is two hops (command queue, replies queue), and the orchestrator must be up for orders to progress.
- Bad, because a forward command still in redelivery when the saga gave up could act after its compensation; closed by tombstones in Milestone 4b (ADR [0011](0011-compensation-tombstones-and-command-ttl.md)).

## More Information

- [architecture.md](../architecture.md) §1a ("Why messaging, not HTTP from the activities"), §13 parts 2 and 3.
- Commits `fb28962` Milestone 4 part 2, `edaa9a9` Milestone 4 part 3, `87c20de` Milestone 4 part 4.
