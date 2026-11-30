# Problem type: idempotency-key-reused

`POST /v1/orders` on Orders.Api answers **422 Unprocessable Entity** with this type when the calling client already used the `Idempotency-Key` it sent for a request with a different body (within the key's lifetime, 24 hours by default).

- **What happened:** nothing was written. The order the key placed earlier is unchanged.
- **What counts as the same body:** the bound request, compared by a SHA-256 fingerprint of its canonical form: property order, whitespace and a price's scale (`10` vs `10.00`) don't matter; every value, and the order of the lines, does.
- **Keys are per client:** another client may use the same key independently.
- **What to do:** if the earlier request's response was lost, that order exists: look it up (`GET /v1/orders?customerId=`) before placing another. To place a genuinely new order, use a new key.

See docs/architecture.md, section 18.
