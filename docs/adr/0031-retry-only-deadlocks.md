---
status: accepted
date: 2026-12-06
---

# 0031. Retry SQL Server deadlocks in the app, and nothing else

## Context and Problem Statement

On SQL Server 2022-CU27-GDR2 a test query was picked as a deadlock victim (error 1205) against the app's own background outbox work. Milestone 7b fixed the test with a retry loop in its fixture. The app had the same exposure and no retry at all: a `POST /v1/orders`, a reservation or a shipment that lost a deadlock became a `500` (or a redelivered message), although SQL Server's own advice for 1205 is "rerun the transaction". Should the app retry database failures, and which ones?

## Considered Options

- **No retry.** Leave a deadlock victim's error to the caller.
- **EF Core's default, `EnableRetryOnFailure`.** `SqlServerRetryingExecutionStrategy` with its built-in list: deadlocks, plus connection failures (10053, 10054, 10060, 64, 233, …), "cannot open database" (4060) and Azure SQL's transient errors (40197, 40501, 40613, …), plus `TimeoutException`.
- **Deadlock-only.** The same strategy, with `ShouldRetryOn` narrowed to a `SqlException` numbered 1205 anywhere in the inner exceptions.

## Decision Outcome

Chosen option: **deadlock-only**, as `DeadlockRetryingExecutionStrategy` in a new building block, `BuildingBlocks.Data`. Orders.Api, Inventory.Api, Shipping.Api and the Storefront's Identity database use it (`UseSqlServer(..., sql => sql.RetryDeadlocks(configuration))`). It is configured under `SqlServer:DeadlockRetry`: 3 retries and a 1 s maximum delay by default, validated to at most 10 retries and 5 s.

- **A deadlock has a known outcome.** SQL Server rolls the victim's whole transaction back before it reports 1205, so nothing the victim wrote was committed, and running it again can't repeat a write. The retry is also likely to succeed, because the partner transaction finishes while the victim waits.
- **A connection error or timeout does not have a known outcome.** If the connection drops, or the command times out, while a write commits, the client can't tell whether the commit reached the server: the transaction may have committed and only its acknowledgement been lost. `EnableRetryOnFailure` would run the write again. For `POST /v1/orders` without an Idempotency-Key, that is a **second order**: nothing in the database tells the two apart (ADR [0020](0020-per-client-idempotency-key.md) made the key optional). EF Core's answer to this, `ExecuteInTransaction` with a verify-succeeded callback, needs per-operation code that proves the commit, which would be a second idempotency mechanism next to the one each endpoint already has. So these errors surface. The caller decides: a partner retries with its Idempotency-Key, a worker's message is redelivered, and each endpoint's idempotency (ADR [0006](0006-idempotent-receivers.md)) replays what was committed.
- **Not retried either:** duplicate keys (2627, 2601), which the Idempotency-Key, reservation and shipment code relies on catching at once, and lock timeouts (1222). A test proves the losing Idempotency-Key insert fails exactly once and is still replayed.
- **No retry** was rejected because it turns an outcome SQL Server tells us is safe to repeat into an error for a partner or a redelivery for a worker.

### Consequences

- Good, because a deadlock victim's request now succeeds after a short wait instead of failing. Proven against real deadlocks on the Testcontainers SQL Server: two app transactions that lock two orders in opposite order both commit, with the victim retried once; and `POST /v1/orders`, made the victim during its single SaveChanges, still places exactly one order, with one Event Grid outbox row and one `OrderPlaced` delivered from MassTransit's outbox. With the retry count set to 0, both tests fail with 1205.
- Good, because the at-most-once reasoning stays where it was: no failure whose commit outcome is unknown is repeated behind the caller's back.
- Bad, because **every explicit transaction must run inside the strategy**. EF Core refuses `BeginTransaction` under any retrying strategy unless it runs inside `db.Database.CreateExecutionStrategy().ExecuteAsync(...)`, which then retries the whole unit, so its body must be safe to run again (start with `ChangeTracker.Clear()` and re-read). The app opens no explicit transaction today. MassTransit 8.5.10's bus outbox delivery service already wraps each pass in the strategy (its source checks `executionStrategy is ExecutionStrategy`), and its in-request outbox only adds entities that the app's own SaveChanges commits; Orders.Api's outbox tests run under the strategy. The three tests that open a transaction were wrapped.
- Bad, because a deadlock that lasts through every retry now surfaces as EF Core's `RetryLimitExceededException` (inner: the last 1205), not a `DbUpdateException`. Every API maps it to a `500`, as before.
- Neutral: connection errors and timeouts still fail fast, as before 7c. In Azure, a managed-instance failover is handled by the caller's retry with its key, or by redelivery, not inside the request.

## More Information

- [architecture.md](../architecture.md) §21 (as built), §12 (the Event Grid dispatcher's remaining duplicate), §18 (the Idempotency-Key race this keeps intact).
- `services/shared-building-blocks/src/BuildingBlocks.Data`, `DeadlockRetryingExecutionStrategyTests`, Orders.Api's `DeadlockRetryTests`.
- Milestone 7c commits: part 1 (the strategy), part 2 (Shipping's catch narrowed to the duplicate-OrderId race, so another `DbUpdateException` is no longer swallowed).
