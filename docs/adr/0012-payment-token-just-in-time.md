---
status: accepted
date: 2026-10-03
---

# 0012. The payment token is fetched just in time, never stored in the saga's history, and history is purged

## Context and Problem Statement

Through Milestone 4, `OrderPlaced` carried the payment-method token, and the saga's input carried it into `ChargePayment`. Durable Functions records inputs and outputs in its task hub history (Azurite locally, a storage account in Azure), so every order's token sat in storage for as long as the history lived. Finished history also grows without bound.

## Considered Options

- Keep the token in the input and rely on access control to the history (the Milestone 4 state, with redacted host logs and a masking `ToString()`).
- Keep the token only in OrdersDb and the gateway; Workers.Payment fetches it just before charging through a key-protected internal endpoint; and purge finished history on a schedule.

## Decision Outcome

Chosen option: **fetch just in time, and purge.**

- `GET /v1/internal/orders/{id}/payment-method` (internal key only; a partner token isn't enough) returns the token; the handler logs nothing.
- Orders.Api stops putting the token in `OrderPlaced` (the field stays, optional and unset, per the additive-only rule), so it is in no outbox row, no Service Bus message and no saga input. `FulfillmentInput` has no token field.
- `PurgeSagaHistory`, hourly, purges `Completed`, `Failed` and `Terminated` instances older than `Fulfillment:HistoryRetention` (7 days).

### Consequences

- Good, because the token lives in two places (OrdersDb and the gateway), proven by a test that serializes every orchestration input, activity input and output and finds it nowhere, and by a live history with the token 0 times.
- Bad, because Workers.Payment depends on Orders.Api again, for this read; a `404` is a decline reply, not a retry loop.
- Bad, because the shipping name and address are still in the history, bounded only by the purge; a stricter design would fetch them just in time too. History from before Milestone 4b kept its tokens until purged.

## More Information

- [architecture.md](../architecture.md) §14 part 2, §12 (risk 2 closed), §13 part 3 (the Milestone 4 exposure).
- Commit `e1c08d6` Milestone 4b part 2.
