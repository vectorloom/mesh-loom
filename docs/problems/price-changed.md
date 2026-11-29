# Problem type: price-changed

`POST /v1/orders` on Orders.Api answers **409 Conflict** with this type when one or more lines carry a `UnitPrice` that isn't the product's current price in Inventory.Api.

- **What happened:** nothing. No order, no outbox row, and no idempotency record was written.
- **The comparison:** exact decimal equality. `10`, `10.0` and `10.00` match a price of 10.00; `9.999` doesn't. There is no tolerance.
- **Extension `priceChanges`:** one entry per refused line: `line` (its zero-based position in `items`), `productId`, `submittedPrice`, `currentPrice`.
- **What to do:** show the customer the current prices, let them confirm, and send the order again with those prices. If you sent an `Idempotency-Key`, you can reuse it: a refused order isn't stored under the key.

See docs/architecture.md, section 18.
