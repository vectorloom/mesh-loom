# Problem type: pricing-unavailable

`POST /v1/orders` on Orders.Api answers **503 Service Unavailable** with this type, and a `Retry-After` header, when it can't read current prices from Inventory.Api after its HTTP client's retries (a network error, a 5xx, a timeout, or an open circuit breaker).

- **What happened:** nothing was written. Orders.Api never falls back to the prices it was sent.
- **What to do:** retry after the `Retry-After` delay. Retrying is safe: no order exists yet, and with an `Idempotency-Key` even a retry that races a success can't place a second order.

See docs/architecture.md, section 18.
