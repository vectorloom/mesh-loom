---
status: accepted
date: 2026-10-01
---

# 0026. The community Event Grid emulator, used as tested, with the consumer built for Azure's behavior and the emulator's

## Context and Problem Statement

Microsoft publishes no Event Grid emulator. Faking Event Grid with a Service Bus topic locally would mean different code locally and in Azure. A community emulator (`workleap/eventgridemulator`, pinned at 0.6.37) works with the official SDK, but it is small, community-maintained, and its pull API differs from Azure's in ways that matter to a consumer.

## Considered Options

- Fake Event Grid with Service Bus locally; real Event Grid only in Azure.
- Use the community emulator with the official GA SDK, probe its namespace-topic API, and build the consumer for both its behavior and Azure's.

## Decision Outcome

Chosen option: **the emulator, probed and pinned**, with these as-tested differences (each a guard in `EventGridEmulatorNamespaceTopicTests`, on a probe topic of its own):

- `deliveryCount` is **always 1**, so Workers.Notification also counts deliveries per CloudEvent id and uses the larger number.
- **Locks never expire**: an unacknowledged event stays invisible until settled, so the worker releases everything it didn't handle on shutdown.
- `Release` returns the event **at once** (the delay is ignored), so the worker pauses after a release.
- `Reject` **deletes**: there is no dead-letter destination, so the alertable `NotificationEventRejected` log is the only trace locally (in Azure the subscription dead-letters to a blob container).
- **In memory only**: a restart loses waiting events (demonstrated; republishing isn't automated).
- An empty receive is held 50 s whatever `maxWaitTime` says, so the SDK network timeout is 65 s.
- **`traceparent` survived**: the emulator keeps the CloudEvents `traceparent` and `tracestate` extensions on pull and push (Milestone 6).
- Separately, the analytics push had been failing silently after an unpinned echo-sink image moved its port (ADR [0027](0027-pin-every-image-and-cdn-asset.md)).

### Consequences

- Good, because the publisher and consumer code are the Azure code, and the emulator's gaps are documented, tested and handled in the worker.
- Bad, because the emulator's readiness probe proves less than it seems (it answers 200 for a subscription that doesn't exist), and lost events on restart are a real gap compared with Azure's retention.

## More Information

- [architecture.md](../architecture.md) §2 ("Honest caveats"), §2b (the table), §2d (traceparent), §12 part 4 (the worker), §10 (Milestone 3e check, steps 4-6).
- Commits `404c81e` Milestone 3e part 2 (probe), `564607a` Milestone 3e part 4, `b121791` Milestone 6 part 1.
