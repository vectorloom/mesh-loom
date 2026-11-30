---
status: accepted
date: 2026-10-01
---

# 0007. Native dead-lettering, delayed redelivery, and an alert when a message is dead-lettered

## Context and Problem Statement

A worker message that keeps failing must stop looping, end up somewhere an operator can see it, and raise an alert. An outage of a downstream API longer than the in-process retries should not dead-letter every order placed during it. MassTransit's defaults use `_error` and `_skipped` queues and publish `Fault<T>` events, which need topics.

## Considered Options

- MassTransit's `_error`/`_skipped` queues and `Fault<T>`.
- The queue's native `$DeadLetterQueue`, with only in-process retries.
- The native DLQ, in-process retries **and** MassTransit's delayed redelivery as scheduled messages on the same queue, with one alertable log event.

## Decision Outcome

Chosen option: **native dead-letter queue, two retry stages, one alert.**

- Every endpoint uses `ConfigureDeadLetterQueueErrorTransport()` and `ConfigureDeadLetterQueueDeadLetterTransport()`, and `PublishFaults = false` (publishing a fault needs a topic, which hangs on the emulator).
- Stage 1: message retry, 3 attempts. Stage 2: delayed redelivery at 30 s, 2 min and 5 min (configurable), each a Service Bus **scheduled message** on the same queue, with a fresh round of in-process retries. A non-transient failure (a 4xx other than 408, 409 and 429) skips both.
- **`MessageDeadLettered`** (EventId 4001, Error) fires when a fault escapes both stages, which is when MassTransit dead-letters (about 7.5 minutes with the defaults). It does **not** wait for `DeliveryCount >= MaxDeliveryCount`: with this transport a handled fault is delivered once, so that condition is almost never true at fault time. `MaxDeliveryCount` (5) covers the other path, deliveries that never finish (a crash, a lost lock), which Service Bus dead-letters natively. The `messages.dead_lettered` metric sits next to the alert.
- Automated reprocessing is out of scope; a runbook covers inspect, decide, resubmit or discard.

### Consequences

- Good, because a 45-50 s outage now goes through delayed redelivery instead of the DLQ (verified live), and every poison message lands in one place per queue.
- Good, because the alert fires once per dead-lettered message (a test catches it firing twice with two consumers on an endpoint).
- Bad, because MassTransit 8's delayed redelivery resets the native TTL unless the envelope carries `expirationTime` (found in Milestone 4b, now handled).
- Bad, because dead-lettered messages never expire; the DLQ needs an operator.

## More Information

- [architecture.md](../architecture.md) §2a (topics hang; scheduled messages; TTL), §10 ("Dead-lettering: how it actually behaves", the DLQ runbook), §11 part 1, §13 part 2 ("Two consumers on one endpoint").
- Commits `f860c93` Milestone 3c, `410cc41` Milestone 3d part 1, `67c2a4f` Milestone 4b part 1.
