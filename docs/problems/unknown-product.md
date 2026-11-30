# Problem type: unknown-product

`POST /v1/orders` on Orders.Api answers **422 Unprocessable Entity** with this type when a line names a product Inventory.Api doesn't know. Inventory.Api has no active/inactive flag, so "unknown" is the only availability rule; stock is checked later, when the saga reserves it.

- **What happened:** nothing was written.
- **Precedence:** an unknown product is reported even if other lines also have a changed price, since such a line can't be priced at all.
- **Extension `unknownLines`:** one entry per line: `line` (its zero-based position in `items`) and `productId`. The `detail` names each line too.
- **What to do:** remove or replace the line and send the order again. If you sent an `Idempotency-Key`, you can reuse it.

See docs/architecture.md, section 18.
