---
status: accepted
date: 2026-11-29
---

# 0020. An optional, per-client Idempotency-Key on POST /v1/orders; refused requests aren't stored

## Context and Problem Statement

A client whose `POST /v1/orders` timed out can't tell whether the order was placed. Without idempotency a retry may place a second order, which is why the Storefront didn't retry the POST at all (ADR [0018](0018-ownership-and-prices-left-to-the-storefront.md)). What does an idempotency key look like, whose namespace is it in, and what is stored under it?

## Considered Options

- Required or optional header.
- Keys global or per client.
- Store every response under the key, or only a placed order.

## Decision Outcome

Chosen option: **optional, per client, only placed orders stored.**

- **Optional**, so existing partners keep working; a client that wants safe retries sends one. **Per client**, because a key is a string the client chooses: two partners both sending `order-1` must not collide, and a cross-client replay would hand one partner another's order.
- **Only a placed order is stored.** A `409`, `422`, `400` or `503` is an answer about that request at that moment; storing it would make the retry after the fix replay the refusal for 24 hours. A client that timed out must be able to retry with the same key whether it was refused or placed.
- The same key with a different body is a `422 idempotency-key-reused`, not a replay. The record (`(ClientId, Key)` primary key, a SHA-256 of the canonical request, the first response byte for byte) is written in the same `SaveChangesAsync` as the order and both outbox rows. The key is checked first, so a replay needs neither Inventory.Api nor the current prices (nor, since Milestone 7, the fraud flag's current value). Racing duplicates resolve to one order through the primary key; keys expire after 24 h.
- The Storefront sends one key per checkout attempt and retries the POST again, after a lost response, a `503`, a gateway `504` or a short `429`.

### Consequences

- Good, because a double click, a lost response and a timed-out attempt each place one order (unit and E2E tests).
- Bad, because the stored response holds the customer id and address for the key's lifetime, in the order's own database.
- Bad, because a client that doesn't send a key gets no protection.

## More Information

- [architecture.md](../architecture.md) §18 (decision 3 and "The Storefront"), §12 (risk 3 closed, with the tests).
- Commits `d5935f0` Milestone 6b part 3, `0399a71` Milestone 6b part 4.
