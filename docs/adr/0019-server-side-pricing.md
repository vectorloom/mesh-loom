---
status: accepted
date: 2026-11-29
---

# 0019. Orders.Api prices every order from Inventory.Api and refuses a changed price (409); the Storefront charges its checkout snapshot

## Context and Problem Statement

Orders.Api used the caller's `UnitPrice` as is (ADR [0018](0018-ownership-and-prices-left-to-the-storefront.md)). The authoritative price is Inventory.Api's. When the price a client sends isn't the current one, what happens? And which price does the Storefront send: the one its checkout page showed, or a fresh read at submit?

## Considered Options

- Silently re-price to the current price.
- Refuse the order (`409`) and list each changed line, so the client can show the new prices and ask again.
- For the Storefront: re-read prices at submit, or keep a server-side **checkout snapshot** of what the page displayed.

## Decision Outcome

Chosen option: **refuse with `409`; the Storefront sends its snapshot.**

- The price a client sends is the price it showed the customer, who agreed to pay it. Re-pricing silently charges an amount the customer never saw: more is an overcharge, less hides a client bug. So Orders.Api prices every line from Inventory.Api (`GET /v1/products/batch`) before the fraud check and before writing anything; a changed price is `409 price-changed` with `productId`, `submittedPrice`, `currentPrice` per line. The comparison is exact `decimal` equality (scale doesn't matter, any tolerance would be a discount a client could take on every line).
- An unknown product is a `422` and wins over a changed price; Inventory.Api unreachable is a `503` with `Retry-After`, never a fallback to the caller's prices. The fraud rule, `OrderPlaced` and the saga see Inventory.Api's prices.
- The Storefront prices the cart once when the checkout page loads and keeps the snapshot (product, quantity, displayed unit price) in the session with the attempt's Idempotency-Key; submit sends exactly that. Prices never come from the browser. A stale snapshot is the same `409` (the customer sees the "prices changed" banner and a fresh snapshot); a cart changed in another tab never reaches Orders.Api.

### Consequences

- Good, because the customer is charged exactly what the page showed, or told why not, and the remaining window is zero.
- Bad, because placing an order now depends on Inventory.Api being up (reads and status updates don't; it isn't in Orders.Api's readiness).
- Bad, because a price change between page load and submit costs the customer a second click.

## More Information

- [architecture.md](../architecture.md) §18 (decision 2, part 5 "The Storefront charges exactly what its checkout page showed"), §12 (risk 2 closed, with the tests).
- Commits `fa45424` Milestone 6b part 2, `e572424` Milestone 6b part 5.
