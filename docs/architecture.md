# Sample Application Architecture — Layered API/Event-Driven Reference

**Audience:** .NET developers & architects
**Scenario:** Order processing / e-commerce — customer places an order; it's validated, paid, has inventory reserved, and shipped, with every step visible as it moves through the layers.
**Stack:** ASP.NET Core MVC + Vue.js 3 + Bootstrap 5 (frontend), ASP.NET Core Web APIs (backend), Azure Service Bus + Azure Event Grid (messaging), Azure Durable Functions (orchestration), Docker Compose (local-first dev).
**Status:** **Milestone 5 in progress** (part 0 done, 2026-10-04; section 15). **Milestone 4b complete** (2026-10-04): the Order Fulfillment saga (Durable Functions) orchestrates the Processing-layer workers over Service Bus and owns every order's status, with compensation on failure (Milestone 4), hardened in Milestone 4b so a stale command can never act on a compensated order and the payment token stays out of the saga's history. Section 1a shows the shape, sections 13 and 14 are the as-built records, and section 12 lists what is closed and what is still open.

---

## 1. Layer-by-layer mapping

### Experience Layer
| Diagram item | Implementation |
|---|---|
| Web application | `Storefront.Web` — ASP.NET Core MVC app, Razor views hosting Vue 3 components (product list, cart, checkout, order status page), styled with Bootstrap 5 |
| Partner interfaces | A small set of endpoints on the Orders API secured with client-credentials OAuth (represents B2B partners submitting orders programmatically) — no separate app needed to keep scope sane |
| Mobile applications | Out of scope for the build, but called out in docs: it would consume the same Orders API, nothing to demo differently |

### Integration Layer
| Diagram item | Implementation |
|---|---|
| APIs | `Orders.Api` — ASP.NET Core Web API, MediatR for CQRS-lite command/query separation, FluentValidation pipeline behaviors |
| Event ingestion | Azure Event Grid (a namespace topic since Milestone 3e) — fan-out of coarse-grained domain events (`OrderPlaced`, `OrderCancelled`, published as data-minimized notification CloudEvents) to multiple independent subscribers (notifications, analytics); real Event Grid both locally (via the [wl-eventgrid-emulator](https://github.com/workleap/wl-eventgrid-emulator) community emulator) and in Azure, see section 2 |
| Message routing | Azure Service Bus queues (no topics; section 2a explains why) — reliable routing of *work*: `OrderPlaced` to `order-placed-trigger`, the saga's commands to `inventory-queue`, `payment-queue` and `shipping-queue`, and the workers' replies to `fulfillment-replies` |
| Transformation | A small adapter/consumer that maps the internal `Order` model to the format the "legacy" ERP expects (anti-corruption layer pattern) |
| Workflow orchestration | Azure Durable Functions implementing the **Order Fulfillment Saga**: Reserve Inventory → Charge Payment → Arrange Shipping → Complete Order, with compensation (release inventory on payment failure, refund on shipping failure). Built in Milestone 4 as **orchestration over messaging**: each step is a command on a worker queue and a reply awaited as an external event (section 1a) |

**Why both Event Grid and Service Bus:** this is deliberate, not redundant — it demonstrates two different integration needs the diagram calls out separately. Event Grid shows lightweight pub/sub fan-out for *notifying* the rest of the system something happened; Service Bus shows durable, ordered queues for *doing* the work that must not be lost. Having both also directly illustrates the diagram's design principle ("each layer evolves independently") since a subscriber can be added to Event Grid without touching the Service Bus work queues at all.

### Processing Layer
| Diagram item | Implementation |
|---|---|
| Background workers | .NET worker processes: `Workers.Inventory`, `Workers.Payment`, `Workers.Shipping`, each owning one Service Bus command queue and, since Milestone 4, a pure task executor for the saga (do the step, reply on `fulfillment-replies`, never touch the order's status); and `Workers.Notification`, which pulls from the Event Grid `notifications` subscription (sections 10–13) |
| Business rules | `Processing.Rules`: hand-rolled rules-as-code (originally planned as NRules; see section 9 for why not). "Orders over $1000 from a first-time customer are flagged for manual review" |
| Validation | FluentValidation, wired in as a MediatR pipeline behavior in `Orders.Api` |
| Asynchronous operations | MassTransit (open source) on top of Azure Service Bus — gives consumer abstraction, retry policies, and the transactional outbox pattern for reliable publishing |

### Enterprise Systems
| Diagram item | Implementation |
|---|---|
| Core applications | `Inventory.Api` and `Shipping.Api` — separate ASP.NET Core services, each with its own database (simulates independently-owned core systems) |
| Legacy platforms | `LegacyErp.Adapter` — deliberately old-style service (stored-procedure heavy, quirky field names) behind the transformation/anti-corruption layer above |
| Data platforms | SQL Server (via Docker) for transactional data in Orders/Inventory/Shipping. *Stretch goal:* a Cosmos DB (emulator) read-optimized store for order history, to show CQRS read/write split |
| External services | `FakePaymentGateway` and `FakeShippingCarrier` — small mock APIs standing in for Stripe/UPS-style third parties |

### Observability & Governance (cross-cutting, all layers)
| Diagram item | Implementation |
|---|---|
| Monitoring | OpenTelemetry SDK in every service, exported to the **.NET Aspire Dashboard** (`mcr.microsoft.com/dotnet/aspire-dashboard`, a single open-source Docker container with a built-in OTLP-based UI for traces/metrics/logs — no Azure needed) |
| Logging | Serilog structured logging everywhere, sink to **Seq** (open source, Docker) for local search |
| Traceability | OpenTelemetry distributed tracing — a single trace follows a request from `Storefront.Web` → `Orders.Api` → Service Bus → worker → `Inventory.Api`, visualized in the Aspire Dashboard |
| Security | ASP.NET Core Identity locally for the storefront login (swap-in note for Azure Entra ID when deployed); OAuth client-credentials for partner API access |
| Operational controls | `Microsoft.FeatureManagement` (open source, works from `appsettings.json` locally, swappable to Azure App Configuration) — e.g. feature-flag the fraud-check rule above |

---

## 1a. Workflow: orchestration over messaging (Milestone 4)

**Before (Milestone 3): choreography.** Each worker did its step, set the order's status itself, and sent the next worker its command. Nothing owned the whole: a declined payment failed the order but left its stock reserved, because no component knew a reservation existed to undo.

```
Orders.Api --OrderPlaced--> order-placed-trigger --> Workers.Inventory --ChargePayment--> payment-queue --> Workers.Payment --ArrangeShipment--> shipping-queue --> Workers.Shipping
                                                       | PUT status                                           | PUT status                                            | PUT status
                                                       v                                                      v                                                       v
                                                     Orders.Api                                             Orders.Api                                              Orders.Api
```

**After (Milestone 4): orchestration over messaging.** The saga, a Durable Functions orchestration with instance id = OrderId, is the single owner of the sequence and of the order's status. It sends one command per step to a worker queue and waits for the worker's reply as an external event; on a failure or a timeout it sends the compensating commands. The workers only do work and reply.

```
Orders.Api --OrderPlaced--> order-placed-trigger --> StartFulfillment --> OrderFulfillmentOrchestrator (instance id = OrderId)
                                                                             |  activities: send one command, PUT /v1/internal/orders/{id}/status
                                                                             v
                 ReserveInventory, ReleaseInventory --> inventory-queue --> Workers.Inventory --.
                 ChargePayment, RefundPayment --------> payment-queue ----> Workers.Payment ----+--> fulfillment-replies --> RelayFulfillmentReply
                 ArrangeShipment ---------------------> shipping-queue ---> Workers.Shipping ---'                               |
                                                                                                                                 v
                                                                               raise InventoryResult / PaymentResult / ShipmentResult /
                                                                               ReleaseResult / RefundResult on instance OrderId
```

- **Why messaging, not HTTP from the activities.** Calling the Enterprise Systems APIs straight from activities would be simpler, but it would make the workers dead code and lose what they already do well: queues that absorb an outage (delayed redelivery, the DLQ and its runbook), idempotent consumers, and the alertable dead-letter event. Here the saga decides and the workers execute, each side keeping its own retry story. A MassTransit state machine would have kept everything on one library but dropped the Azure Functions/Durable angle this sample exists to show. Both alternatives go into the Milestone 7 decision records.
- **What it costs.** Two hops per step (command queue, then replies queue) instead of one call, and a component (the orchestrator) that has to be up for orders to progress. Durable Functions makes the latter cheap: replies wait on `fulfillment-replies` while the orchestrator is down, and an instance resumes from its history when it comes back (verified in section 10).
- **What it buys.** One place that knows the order's whole story, compensation that can't be forgotten (the decline that stranded stock in Milestone 3 now releases it), timeouts on every step, and an inspectable history per order.

---

## 2. Event Grid: a namespace topic, and a community emulator used deliberately and transparently

Azure Service Bus ships an official local emulator (`mcr.microsoft.com/azure-messaging/servicebus-emulator`); Event Grid does not have a Microsoft-published one. Earlier drafts of this design worked around that by faking Event Grid's fan-out with a Service Bus topic locally, swapping in real Event Grid only for an eventual Azure deployment. That workaround is no longer necessary: [workleap/wl-eventgrid-emulator](https://github.com/workleap/wl-eventgrid-emulator) is an open-source (Apache 2.0), Docker-distributed Event Grid emulator that supports both push (webhook) and pull delivery, both Custom Topics (EventGridEvents/CloudEvents) and Namespace Topics (CloudEvents), and — critically — works with the **official** Azure SDK pointed at the emulator's endpoint instead of Azure's, with auth ignored locally. That means the exact same publisher/subscriber code runs unchanged locally and in a real Azure deployment; only the endpoint in configuration differs.

**The topology: one namespace topic, two subscriptions (since Milestone 3e).**

```
Orders.Api --(outbox)--> order-events   (Event Grid namespace topic, CloudEvents 1.0)
                           |-- notifications  queue subscription (pull) --> Workers.Notification
                           '-- analytics      push subscription         --> Event Hubs in Azure
                                                                             (analytics-sink echo container locally)
```

**Why a namespace topic.** Until Milestone 3e this was a basic *custom* topic with a pull subscription and a webhook push subscription. That works in the emulator but can't be built in Azure: **pull delivery exists only on Event Grid namespace topics**, basic custom topics are push-only, and namespace topics accept only CloudEvents 1.0. A namespace topic's push delivery is documented for **Event Hubs**, so analytics goes to an event hub in Azure, which is also where an analytics pipeline would want it. Locally the `analytics-sink` echo container stands in for that event hub (the emulator can only push over HTTP). Microsoft Learn now also documents webhook push for namespace topics, but only through a preview API version; see 2b for that check and for everything the emulator does differently from Azure.

- All eventing still goes through an `IIntegrationEventBus` abstraction in code, and the pub/sub fan-out is a *real* `EventGridIntegrationEventBus` implementation, backed by the emulator locally and real Event Grid in Azure, not a Service Bus topic standing in for it. Orders.Api's `EventGridOutboxDispatcher` publishes with the GA `Azure.Messaging.EventGrid.Namespaces` `EventGridSenderClient`. Its configuration is `EventGrid:Endpoint` (the namespace endpoint: `http://eventgridemulator:6500` locally, `https://<namespace>.<region>-1.eventgrid.azure.net` in Azure), `EventGrid:TopicName` (`order-events`) and `EventGrid:AccessKey`. Workers.Notification consumes `notifications` with `EventGridReceiverClient` (section 12).
- **The CloudEvent**, built by `EventGridOutboxDispatcher.ToCloudEvent`: `id` = the integration event's `EventId` (the outbox row's key, so a re-send after a failed attempt carries the same id and subscribers can deduplicate), `type` = a **versioned** name (`MeshLoom.Orders.OrderPlaced.v1`), `source` = `/services/orders-api`, `subject` = `orders/{OrderId}`, `time` = when the event occurred, `datacontenttype` = `application/json`.
- **Data minimization: the payload is not `OrderPlaced`.** `OrderPlaced` carries the payment-method token and the shipping address, because the Service Bus workers need them to charge and ship. A notifications/analytics fan-out has no use for either, so the Event Grid leg publishes a separate contract, `Integration.EventBus.Notifications.OrderPlacedNotificationV1` (`OrderId`, `CustomerId`, `TotalAmount`, `ItemCount`, `RequiresReview`, `OccurredAtUtc`, camelCase JSON). `EventGridIntegrationEventBus` maps to it **when it enqueues**, so the outbox row never holds the token or address either. Rows written before 3e, which do hold the full event, are re-mapped by the dispatcher before sending. Tests assert that neither the serialized payload, the outbox row, nor the delivered CloudEvent (pulled and pushed) contains the token or the address. Service Bus keeps the full `OrderPlaced`. `OrderCancelled` has its own `OrderCancelledNotificationV1` (`MeshLoom.Orders.OrderCancelled.v1`), though nothing raises it yet.
- Service Bus (emulator locally, real Service Bus in Azure) is unchanged and still owns the reliable command queues (`payment-queue`, `inventory-queue`, `shipping-queue`), plus `order-placed-trigger`, the only queue `OrderPlaced` itself is routed to (as of Milestone 3a — see section 8), and since Milestone 4 `fulfillment-replies`. The saga consumes `order-placed-trigger` and `fulfillment-replies`; the workers consume the command queues.
  - *Note on `inventory-queue`* (recorded here because `infra/servicebus-config/Config.json` can't hold comments): declared since Milestone 2 but unused through Milestone 3, when the inventory step started from `order-placed-trigger` itself and the workers sent explicit commands on to `payment-queue` and `shipping-queue`. **Since Milestone 4 it carries `ReserveInventory` and `ReleaseInventory`** from the saga to Workers.Inventory, and the workers reply on a fifth queue, `fulfillment-replies` (section 13).
- **Honest caveats, stated plainly rather than glossed over:** this is a small (~20-star), community-maintained project, not a Microsoft-supported tool — reasonable to build a sample on, but not something to imply carries Azure's own guarantee. Its README is explicit that the Event Grid webhook-validation handshake isn't emulated (irrelevant here since subscribers are internal services, not arbitrary external webhooks), that its retry behavior "is not guaranteed to be 100% accurate" relative to real Event Grid, and that it keeps events **in memory only**: restarting it loses every pending event. Its pull API differs from Azure in ways that matter to a consumer (no lock expiry, a delivery count stuck at 1, no dead-lettering); 2b lists them, each pinned by a guard test. All of this is called out in `docs/architecture.md` and gets its own ADR.
- **One real design consequence:** Orders.Api's transactional-outbox guarantee (see `build-instructions.md`) was originally scoped around MassTransit's Service-Bus-native outbox. Now that the same committed order needs to reliably reach *two* destinations — Service Bus queues and the Event Grid topic — the outbox is split: MassTransit's EF Core outbox still covers the Service Bus leg, and a second, purpose-built EF Core outbox table + dispatcher covers the Event Grid leg via the official SDK. Two small, well-understood mechanisms, each scoped correctly to what it delivers to, rather than stretching one mechanism to cover a transport it wasn't designed for.

---

## 2a. MassTransit against the Service Bus emulator: what actually works

Everything below was confirmed by direct testing against the emulator container, not inferred from documentation.

**Image versions tested (pinned since Milestone 3b).** `mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1` (digest `sha256:5a96d893…a9b3`, which `latest` pointed to when pinned), backed by `mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04`. Both are defined once in `infra/docker-compose.yml`'s `x-images` anchors and once in `services/shared-building-blocks/tests/TestImages.cs` for the Testcontainers fixtures, and `ComposeImagesMatchTestImagesTests` fails if they drift. The emulator's own database used to be `azure-sql-edge:latest` in compose (digest `sha256:902628a8…42cf`, no matching version tag), while Testcontainers ran it on `mssql/server:2022-CU14`. Rather than pin a retired image by digest in compose while tests ran something else, both now use the one pinned `mssql/server` image, the same one the services' own SQL Server uses.

**The management API works (Milestone 3b finding, replacing the Milestone 2/3a claim).** Milestone 2 recorded that the HTTP port (`5300`, `EMULATOR_HTTP_PORT`) served only `/health`, answered every management path with a generic Atom feed, and had no working AMQP peek. On emulator 2.0.1 none of that holds, in either environment:

- `ServiceBusEmulatorManagementApiTests` (Testcontainers) and a one-off manual run of the same probe against the docker-compose emulator both succeed. `CreateQueueAsync` on a random queue, then `GetQueueAsync` returns that name, a message sent to it is received within 10 seconds, and `DeleteQueueAsync` removes it (`QueueExistsAsync` → false; `GetQueueAsync` on an unknown queue correctly throws `MessagingEntityNotFound`). `GetQueuesAsync` lists exactly the four `Config.json` queues (five since Milestone 4 added `fulfillment-replies`, section 2c).
- `PeekMessageAsync` works too (verified manually against compose).
- The old diagnostic that "proved" otherwise only checked that `CreateQueueAsync` didn't throw. It has been replaced by that decisive round-trip test, which also acts as the guard: an emulator upgrade that changes the behavior fails it.

Queues *can* therefore be auto-provisioned at runtime. **`Config.json` stays the declared source of truth anyway**: the topology is explicit and reviewable in one file, identical across compose, Testcontainers and every service, instead of being whatever the first service to start happened to create.

**Topics are the exception: topic operations hang (Milestone 3c finding).** On the same 2.0.1 image, `ServiceBusAdministrationClient.GetTopicsAsync` against the compose emulator doesn't answer within 20 seconds; queue calls on the same port answer in about 100 ms. This surfaced in Workers.Inventory: when a consumer faulted after its retries, MassTransit tried to publish a `Fault<OrderPlaced>` event, which needs a `MassTransit/Fault--…` **topic**. The publish hung inside the consume, so the endpoint never dead-lettered the message and never logged the failure. The message's lock lapsed and Service Bus redelivered it (MassTransit logged `R-DUPE`) until `MaxDeliveryCount` dead-lettered it natively several minutes later. Every consumer endpoint therefore sets **`PublishFaults = false`**. Nothing subscribes to `Fault<T>`, and our topology is queue-only (`Config.json` declares no topics). Don't introduce topic-based publishing against the emulator without re-testing this.

**Scheduled messages on a queue work; cancelling them doesn't (Milestone 3d finding).** The workers' delayed redelivery (section 11) re-sends a failed message to its own queue as a Service Bus *scheduled* message, so scheduling was probed first. `ServiceBusEmulatorSchedulingTests` (Testcontainers, next to the management round-trip test) and a manual run against the compose emulator agree:

- `ScheduleMessageAsync` on a queue holds the message back and delivers it at its `ScheduledEnqueueTime`. A 15 s schedule arrived after 15.1–15.2 s, on both a runtime-created queue and a `Config.json` one (`shipping-queue`), and nothing was receivable before then. While it waits, peek shows it with `State = Scheduled`.
- `CancelScheduledMessageAsync` **is not honored.** It returns successfully and the message disappears from peek, but it is still delivered at its scheduled time. Delayed redelivery never cancels anything, so it isn't affected. Don't build on cancellation (for example, timeouts that get cancelled) without re-testing. The guard test asserts the current behavior, so a fixed emulator will fail it, and then this paragraph needs updating.
- One trap when probing: on a freshly started emulator, opening the first AMQP links takes several seconds. A probe that computes the schedule time before its links are open sees the message "early". The guard opens both links first.

**Per-message time-to-live works, dead-lettering on expiration works, and MassTransit's delayed redelivery keeps an expiry only if the envelope carries it (Milestone 4b finding).** Probed before the saga's forward commands were given a time-to-live, and pinned by `ServiceBusEmulatorTtlTests` (`OrderFulfillment.Tests`, Testcontainers, on runtime-created queues):

- A message sent with `TimeToLive` = 3 s is not receivable 6 s later. On a queue without `DeadLetteringOnMessageExpiration` it is simply gone (not in the DLQ either).
- On a queue with `DeadLetteringOnMessageExpiration = true` it moves to the `$DeadLetterQueue` with `DeadLetterReason = TTLExpiredException` ("The message expired and was dead lettered."). `Config.json` now sets it on `inventory-queue`, `payment-queue` and `shipping-queue` (a guard reads it back through the management API), so an expired forward command leaves a trace an operator can see and discard (the runbook in section 10).
- **MassTransit 8's delayed redelivery resets the native time-to-live**: the scheduled copy of a message sent with a 2-minute TTL arrived with the queue default (55 minutes), because the copy is a new message and MassTransit only carries what its envelope says. When the envelope has an `expirationTime`, the copy keeps the original absolute expiry (its TTL is the time remaining, the expiry matches to within a second). `MassTransitEnvelope.Create` therefore writes `expirationTime` whenever it sets a `TimeToLive`, and the guard covers both cases.
- A scheduled copy whose expiry falls before its scheduled time can't be delivered in time; it expires instead (and is dead-lettered on the command queues). That is the intended outcome for a stale forward command.

**Runtime queue creation on a long-running compose emulator (Milestone 3d observation).** Against the compose emulator after about 21 hours of uptime, `GetQueueAsync("payment-queue")` answered in 0.4 s, but `CreateQueueAsync` on a new name first failed with an HTTP error, then hung past a 20 s timeout. A freshly started Testcontainers emulator creates, uses and deletes runtime queues fine (both guard tests). Nothing in this repo creates queues at runtime (`Config.json` is the topology), so this only qualifies the 3b statement above: runtime management worked on a fresh compose emulator, not necessarily on a long-running one.

**Config.json must be mounted at `/ServiceBus_Emulator/ConfigFiles/Config.json`.** Mounted anywhere else, the emulator silently starts with its built-in defaults (`queue.1`, `topic.1`) and none of our queues exist — which surfaces as "messaging entity could not be found" errors that look like a connectivity problem. This, together with a SQL credentials mismatch that crash-looped the emulator (it reads `MSSQL_SA_PASSWORD`, not `SQL_USERNAME`/`SQL_PASSWORD`), explains the original multi-hour `IBusControl` startup hang.

**MassTransit v8 still works against it, with two accommodations, both handled by the shared helpers in `BuildingBlocks.Messaging` (`services/shared-building-blocks/src/BuildingBlocks.Messaging`), which every Service Bus-connected service uses — Orders.Api now, the workers from Milestone 3c:**

- MassTransit v8 (the last non-commercial major version) has no built-in emulator mode — that shipped in the paid v9. `AddServiceBusClients()` registers a `ServiceBusClient` and `ServiceBusAdministrationClient` from `ServiceBus:ConnectionString` / `ServiceBus:AdminConnectionString`, and `cfg.UseServiceBusEmulatorHost(context)` (called inside the caller's own `UsingAzureServiceBus`) passes them to the custom-clients overload, `Host(uri, ServiceBusClient, ServiceBusAdministrationClient)`. The administration client gets real answers from emulator 2.0.1, so MassTransit's topology checks succeed against the pre-declared queues. Callers still own `AddMassTransit` itself: Orders.Api adds its EF Core outbox inside it, and workers will register consumers.
- The emulator enforces a 1-hour ceiling on entity time-to-live/auto-delete-on-idle, well below MassTransit's defaults, so `ServiceBusEmulatorSupport.LowerEntityDefaultsForEmulator` (called by `UseServiceBusEmulatorHost`) lowers those process-global defaults before the bus is configured.

The connection strings are read from the built container's `IConfiguration` when the clients are first resolved, not from `builder.Configuration` at registration. With minimal hosting, `WebApplicationFactory`'s `ConfigureAppConfiguration` overrides only apply at `Build()`. Reading eagerly left Orders.Api's integration tests dialing docker-compose's `servicebus-emulator`/`eventgridemulator` hostnames instead of the Testcontainers endpoints, so neither outbox ever delivered in tests, and host shutdown hung while the bus retried. Fixed in Milestone 3a, together with the same eager read of `EventGrid:Endpoint`.

**Verified:** the send path (order POST → EF outbox → `order-placed-trigger`, no errors, outbox drained) and the receive path (a consumer on a pre-provisioned queue starts and consumes a message, both with default consume topology and with `ConfigureConsumeTopology = false` — identical results, so the flag is unnecessary). **Not yet verified:** topics and subscriptions (`Config.json` currently declares none), and behavior under load. *(Milestone 3d verified a full worker chain under redelivery against the compose emulator, including a delayed redelivery delivered as a native scheduled message: see the end-to-end check at the end of section 10.)*

**Readiness checks.** `ServiceBusHealthCheck` (also in `BuildingBlocks.Messaging`, registered via `AddServiceBusQueueCheck(queueName, tags: ["ready"])`) opens an AMQP sender link to the given queue (`CreateMessageBatchAsync`), which proves connectivity and that the queue exists without sending or locking a message. It predates the 3b finding above: an administration-client check would also work now, but the sender link tests the data plane the service actually uses, so it stays. Orders.Api probes `order-placed-trigger`; each worker will probe the queue it consumes.

All of this is emulator-only scaffolding: real Azure Service Bus needs neither the lowered TTL defaults nor the separate admin port. So it's local-dev accommodation, not a change to the real-deployment code path. Worth its own line in the Milestone 7 ADR about the Service Bus emulator, alongside the existing Event Grid emulator caveats above.

---

## 2b. Event Grid namespace topics against the emulator: what actually works (Milestone 3e)

Probed before anything was built on it, the same way as Service Bus in 2a: first by hand against the compose emulator (a scratch console app), then as guard tests, `EventGridEmulatorNamespaceTopicTests` (Orders.Api.Tests, next to the Service Bus guards). The guards run on a probe topic of their own (`emulator-probe`, shaped like `order-events`: one pull subscription and one push subscription), so they never take events the Orders.Api tests publish. Each assertion pins today's behavior, including where it differs from Azure, so an emulator upgrade that changes something fails there and this section needs updating.

**Image and SDK.** `workleap/eventgridemulator:0.6.37`, which `latest` pointed to when pinned (digest `sha256:a366e9bf…02bb`). It's pinned like the other images: an `x-images` anchor in compose, `TestImages.EventGridEmulator`, and `ComposeImagesMatchTestImagesTests`. Client: the GA **`Azure.Messaging.EventGrid.Namespaces` 1.1.0**, i.e. `EventGridSenderClient` and `EventGridReceiverClient`, not the older beta `EventGridClient`/`ReceiveCloudEventsAsync` that the emulator's README still shows.

**What Azure documents (re-checked on Microsoft Learn, 2026-10-01).**

- Pull delivery exists only on namespace topics, and namespace topics take only CloudEvents 1.0 ("Pull delivery is supported for topics in an Event Grid namespace"; concepts page dated 2026-06-11, updated 2026-08-27). Basic custom topics are push-only, so the old custom-topic-plus-pull-subscription shape couldn't be deployed as is.
- **Changed since this step was planned: webhook push for namespace topics is now documented.** The push-delivery overview (2026-08-27) lists "Event Hubs" and "Webhooks" as supported handlers. A webhook handler page and a CLI quickstart exist, but the quickstart creates the subscription with the **preview** ARM API version `2024-06-01-preview`, and the same pages still say "Event Hubs is supported as a destination for subscriptions to namespace topics" in their "Important" notes. The design therefore stays as planned: **analytics → Event Hubs** in Azure (documented without a preview caveat), with the local echo container standing in for it. If webhook push for namespaces reaches GA, the analytics subscription could point at an HTTP endpoint directly; nothing in the code depends on that choice.
- Release can take a delay, and Reject dead-letters the event when the subscription has a dead-letter destination (a storage blob container); otherwise Reject drops it. The receive lock defaults to 60 s, and each delivery reports `deliveryCount` in its broker properties.

**What the emulator does (0.6.37, verified by the guards and by hand against compose):**

| Operation | Emulator | Azure |
|---|---|---|
| `SendAsync` to `topics/{topic}:publish` | Accepted, over plain `http://` with `AzureKeyCredential` (the key is ignored). No workaround needed. | HTTPS, key or Entra ID |
| `ReceiveAsync` | Returns **at most one** event per call, whatever `maxEvents` says. An empty receive is held for a fixed **50 s**, whatever `maxWaitTime` says. | Up to `maxEvents`, waits up to `maxWaitTime` (10–120 s) |
| `AcknowledgeAsync` | Event gone | Same |
| `ReleaseAsync` | Back on the queue **at once**, even with `ReleaseDelay.TenSeconds` (accepted, ignored) | Back after the delay |
| `deliveryCount` | **Always 1**, on every redelivery | Counts deliveries |
| `RejectAsync` | Deleted, never redelivered (there is no dead-letter destination) | Dead-lettered if configured, else dropped |
| Lock expiry | **None.** An unacknowledged event stays invisible until settled: still not redelivered after 65 s, and its original lock token still acknowledged it afterwards. | Redelivered after the lock (60 s default) |
| Ack of an unknown lock token | `200`, token listed under `failedLockTokens` ("invalid token") | `200` with failed tokens |
| Push subscription | Gets its own copy of every event sent to the topic: one `POST` per event, `Content-Type: application/json`, body a **JSON array** of structured-mode CloudEvents, plus `aeg-delivery-count`, `aeg-event-type: Notification` and related headers. | Event Hubs: each event an AMQP message carrying the CloudEvent |

Other observations:

- The custom-topic route (`/{topic}/api/events`) and the namespace route feed the same subscribers. Events Orders.Api had published to the old custom topic were sitting in `pull://notifications` when the probe first drained it.
- The probe also found that **the analytics push had been failing since an unpinned image update**: `mendhak/http-https-echo:latest` moved its listening port from 80 to 8080, so every push to `http://analytics-sink/...` failed and the emulator retried on its schedule (10 s, 30 s, 1 min, 5 min, …). The sink is now pinned (`mendhak/http-https-echo:42`), the push URL names port 8080 and compose maps `6501:8080`.

**Consequences for Workers.Notification (section 12):**

- `deliveryCount` can't stop a poison loop locally, because it never grows. The worker still honors it, since it's what Azure gives it, but it also counts attempts per CloudEvent id itself and uses the larger number.
- A release comes straight back, so the worker pauses after releasing anything instead of spinning on it.
- It doesn't rely on `maxWaitTime`. Its SDK network timeout (65 s) sits above the emulator's 50 s hold, and it never cancels a receive sooner on purpose, because of the next point.
- A crashed worker's unacknowledged events are **stranded until the emulator restarts**, which also loses them: there's no lock expiry. On shutdown the worker therefore releases everything it received but didn't handle.
- **Persistence: none.** Everything is in memory ("If you restart the emulator, all pending messages will be lost", per its README). A restart drops events waiting in `notifications`, events in flight, and pushes still being retried. That's acceptable for local development and is the main gap compared with Azure, where an undelivered event is kept for the topic's configured event retention (days, not process lifetime).
- A receive cancelled while an event arrives could leave that event in flight, and so stranded the same way. The window is small, and only shutdown or a client timeout cancels a receive.

---

## 2c. Durable Functions and Service Bus triggers against the local stack: what actually works (Milestone 4)

Probed before any saga logic was written, the same way as 2a and 2b: by hand against the compose stack (temporary probe functions in the orchestrator, removed in part 3), then pinned by guard tests in `OrderFulfillment.Tests`.

**.NET 10 is supported; nothing was downgraded.** `services/order-fulfillment-orchestrator` stays on `net10.0`. The Functions host image `mcr.microsoft.com/azure-functions/dotnet-isolated:4.1055.150-0-dotnet-isolated10.0` (what `4-dotnet-isolated10.0` pointed to when pinned, digest `sha256:0bef6176…0b56`) runs the isolated worker on .NET 10.0.12 (the host logs `runtime=dotnet-isolated;actualVersion=10.0.12`). Packages: `Microsoft.Azure.Functions.Worker` 2.52.0, `Microsoft.Azure.Functions.Worker.Sdk` 2.0.7, `Microsoft.Azure.Functions.Worker.Extensions.DurableTask` 1.19.2 (it loads the host-side Durable extension 3.15.2) and `Microsoft.Azure.Functions.Worker.Extensions.ServiceBus` 5.24.0. A probe orchestration calling one activity completed (`"activity ran on net10 (10.0.12)"`), and its history was read back through the status endpoint.

**Durable storage: Azurite, as planned.** `mcr.microsoft.com/azure-storage/azurite:3.37.0` (pinned like every image: an `x-images` anchor in compose, digest `sha256:830430c1…1fd5`; compose-only, since no test runs it) holds the task hub's queues, tables and blobs, with a named `azurite-data` volume so orchestration history survives recreating the container. It runs with `--loose --skipApiVersionCheck`, because the storage SDKs inside the Durable extension can be newer than the API versions an Azurite release knows. The task hub is named `OrderFulfillment` in `host.json` (the default is `TestHubName`).

*The newer alternative:* the **Durable Task Scheduler** is Microsoft's managed Durable backend, and it has a local emulator image (`mcr.microsoft.com/dts/dts-emulator`) with its own dashboard for browsing orchestrations. Using it means a different storage provider (the `…DurableTask.AzureManaged` extension and a scheduler connection string instead of `AzureWebJobsStorage`), and in Azure it is a separate resource rather than the storage account a Function App already has. It wasn't evaluated here. The orchestrator code doesn't depend on the backend, so switching later is a configuration change.

**Hosting findings (each pinned by `HostingConfigurationTests`):**

| Finding | Consequence |
|---|---|
| Outside Azure, starting an orchestration through the `[DurableClient]` binding throws `Webhooks are not configured … WEBSITE_HOSTNAME is not set`. | Compose sets `WEBSITE_HOSTNAME: localhost:5111`, the address the status URLs should point at. |
| The built-in Durable HTTP API (`/runtime/webhooks/durabletask/instances/{id}?showHistory=true`) answers `401` without the `durabletask_extension` system key, even with `AZURE_FUNCTIONS_ENVIRONMENT=Development`. | `AzureWebJobsSecretStorageType: files`: the host generates its keys into `/azure-functions-host/Secrets/host.json` inside the container instead of Azurite blobs, so they can be read with `docker exec` (below). No key is committed or configured. |
| The host image listens on port 80 and ships curl. | Compose maps `5111:80`; the healthcheck curls `/health/ready`. `host.json` sets an empty HTTP route prefix, so the health functions are `/health` and `/health/ready` like every other service. |

Reading an instance's status and history locally (bash):

```bash
key=$(docker exec mesh-loom-order-fulfillment-orchestrator sh -c \
  "grep -A2 durabletask_extension /azure-functions-host/Secrets/host.json | grep value | cut -d'\"' -f4")
curl -s "http://localhost:5111/runtime/webhooks/durabletask/instances/<instanceId>?showHistory=true&showHistoryOutput=true&code=$key"
```

**Service Bus triggers work against the pinned emulator.** A function with `[ServiceBusTrigger("fulfillment-replies", Connection = "ServiceBusConnection")]`, where `ServiceBusConnection` is the emulator connection string with `UseDevelopmentEmulator=true`, received a message that a real MassTransit 8 bus had sent to that queue, bound as `ServiceBusReceivedMessage` (content type `application/vnd.masstransit+json`, delivery 1). No workaround was needed. The host logs that `AutoCompleteMessages` is forced to `true` for isolated functions: a function that returns completes the message, and one that throws abandons it, so Service Bus redelivers it until the queue's `MaxDeliveryCount` (5) dead-letters it natively.

**MassTransit's envelope: a small helper, not MassTransit's Functions integration.** Orders.Api and the workers speak MassTransit's JSON envelope, so the orchestrator must read and write it. MassTransit's Azure Functions integration (`MassTransit.WebJobs.ServiceBus`) targets the in-process WebJobs model, not the isolated worker, and its current releases are the commercial v9. So `OrderFulfillment.Orchestrator.Messaging.MassTransitEnvelope` reads and writes the envelope itself: `messageType` (`urn:message:<Namespace>:<Type>`), `messageId`, `correlationId`, `conversationId`, source and destination addresses, `sentTime`, empty `headers`, and the message as camelCase JSON, with content type `application/vnd.masstransit+json`. `ServiceBusCommandSender` sends a command that way to one named queue (send only, never publish, per 2a), with the envelope's and the native `MessageId` set to the command's `CommandId`.

- **MassTransit 8 does not set the native Service Bus `CorrelationId`**, only the envelope's `correlationId`. Anything matching replies to orders reads the envelope (or the reply's own `OrderId`), never `ServiceBusReceivedMessage.CorrelationId`. The helper sets both on what it sends.
- **Verified live:** a `ChargePayment` sent from inside a function by the helper to `payment-queue` was consumed by the running Workers.Payment (for an order the Milestone 3 chain was shipping at the time; the gateway replayed the original charge, since its idempotency key is the OrderId).
- **Guards** (`MassTransitEnvelopeCompatibilityTests`, Testcontainers, the pinned emulator with the repo's `Config.json`): a message sent by a real MassTransit bus to `fulfillment-replies` is received and parsed by the helper, and a command sent by `ServiceBusCommandSender` to `payment-queue` is consumed by a real MassTransit receive endpoint with the same body, `CorrelationId` and `MessageId`. `MassTransitEnvelopeTests` cover the format and the rejection of anything that isn't an envelope.
- What the guards can't run in `build-all.sh` is the Functions host itself (it needs the host image). The saga's end-to-end tests (part 4, `MESHLOOM_E2E=1`) exercise the triggers against compose on every opt-in run.

**The app lease after a recreate (Milestone 5 finding).** The Durable extension takes an app lease on the task hub (`useAppLease`, lease 60 s, renewed every 25 s) and, by default, retries acquiring it only every **5 minutes**. A container that is killed (as `docker compose up -d` does when it recreates one) doesn't release its lease, so the new container's first attempt fails and it then runs **no orchestration for up to 5 minutes**, although `/health/ready` answers within seconds. The stale-command E2E tests, which recreate the orchestrator, failed on exactly that in Milestone 5's first gate runs. Compose therefore sets `AzureFunctionsJobHost__extensions__durableTask__appLeaseOptions__acquireInterval: "00:00:10"` (measured: lease acquired 14-15 s after two back-to-back recreates); `host.json` keeps the defaults for Azure, and `HostingConfigurationTests` pins the override. The host logs `Host lock lease acquired` when it has it, which is what the E2E fixture waits for.

**`fulfillment-replies`** is declared in `Config.json` with the same settings as the other queues (`MaxDeliveryCount` 5, TTL 55 min, lock 1 min). The emulator reads `Config.json` only at start, so an existing compose emulator needs `docker compose -f infra/docker-compose.yml restart servicebus-emulator` to get it.

---

## 3. Repo layout

One repo, but **one .NET solution per independently deployable service** rather than a single root solution — each service can be opened, built, and tested in isolation, which is closer to how a real microservices codebase is organized. On top of that, every service that owns data splits **entity/domain models** and **wire-format DTOs** into their own separate library projects — e.g. `Orders.Domain` (EF Core entities, private to Orders.Api) vs. `Orders.Contracts` (the DTOs other services reference to call Orders.Api, the one thing deliberately reused across service boundaries, much like depending on a client SDK for a real external API). Sharing a service's Domain would couple services to the same schema; sharing its Contracts is normal and safe. Shared, non-deployable class libraries with no single owning service (the event bus abstraction, observability helpers, business rules) live together under `shared-building-blocks` with their own solution, and both Contracts and shared-building-blocks projects are pulled into consuming services via a plain project reference rather than a NuGet feed (simpler for a sample; noted as a tradeoff in the ADRs).

```
/services
  /storefront-web                  Storefront.sln              (ASP.NET Core MVC + Vue3 + Bootstrap5;
                                                                  references Orders.Contracts, Inventory.Contracts)
  /orders-api                      Orders.sln
      Orders.Domain                                             (entities — private to this service)
      Orders.Contracts                                          (DTOs — referenced by other services)
      Orders.Infrastructure                                     (EF Core DbContext + migrations)
      Orders.Api                                                (MediatR, FluentValidation, maps Domain <-> Contracts)
  /order-fulfillment-orchestrator  OrderFulfillment.sln          (Durable Functions saga; as built it references
                                                                  only Orders.Contracts plus Integration.EventBus,
                                                                  BuildingBlocks.Messaging and .ServiceAuth: it
                                                                  reaches the other services through the workers)
  /workers-payment                 Workers.Payment.sln
  /workers-inventory                Workers.Inventory.sln
  /workers-shipping                 Workers.Shipping.sln
  /workers-notification             Workers.Notification.sln
  /inventory-api                    Inventory.Api.sln            (same Domain/Contracts/Infrastructure/Api shape as Orders)
  /shipping-api                     Shipping.Api.sln             (same shape)
  /legacy-erp-adapter                LegacyErp.Adapter.sln        (Contracts + host only — no domain of its own)
  /fake-payment-gateway              FakePaymentGateway.sln       (Contracts + host only, like a third-party SDK)
  /fake-shipping-carrier             FakeShippingCarrier.sln      (Contracts + host only)
  /api-gateway                      Gateway.sln                  (phase 3 — YARP, stands in for API Management locally)
  /shared-building-blocks           BuildingBlocks.sln           (Integration.EventBus, BuildingBlocks.Messaging,
                                                                  BuildingBlocks.Observability, Processing.Rules —
                                                                  genuinely common code with no single owning service;
                                                                  plus BuildingBlocks.ServiceAuth since Milestone 3a,
                                                                  see section 8)
/infra
  docker-compose.yml               (SQL Server, Service Bus emulator, Seq, Aspire Dashboard, all services)
  servicebus-config/
  /bicep                           (phase 2 — real Azure deployment)
/docs
  architecture.md
  coding-standards.md
  adr/
README.md
global.json
build-all.sh                       (builds/tests every services/*/*.sln — there's no single root solution)
```

13 solutions, ~35 projects by the end. Full milestone-by-milestone build instructions for this layout, including exact Claude Code prompts, live in the companion doc `build-instructions.md`.

---

## 4. Phased build plan

**Phase 1 — MVP, fully local, all layers present**
Storefront checkout → Orders API → Service Bus (emulator) → Durable Functions saga → Inventory/Shipping/Payment workers and APIs → Aspire Dashboard + Seq for observability. One database technology (SQL Server) throughout. This alone proves every box in the diagram end to end.

**Phase 2 — Enhancements**
Cosmos DB (emulator) as a CQRS read-store for order history; real Event Grid swapped in via the abstraction; Bicep templates for an actual Azure deployment (App Service or Container Apps, Service Bus, SQL, Event Grid, API Management, Application Insights); Entra ID auth.

**Phase 3 — Governance polish**
API Management policies (or YARP locally as a stand-in gateway) for rate limiting/routing; feature flags wired into a real scenario; a short architecture-decision-records (ADR) set explaining each Azure-vs-open-source choice, for the target audience of architects evaluating the same decisions.

---

## 5. Decisions made

1. Repo: pushed to GitHub as `vectorloom/mesh-loom`.
2. .NET version: .NET 10 throughout.
3. Vue.js integration: via CDN (`<script>` tag in Razor views), no build tooling.
4. Build cadence: milestone-by-milestone, stopping for review after each — see `build-instructions.md`.
5. Repo structure: one solution per independently deployable service (see section 3 above), not a single root solution.

---

## 6. As-built: Enterprise Systems layer (Milestone 1)

Kept here so this design doc stays a truthful reference, not just the original plan — this section is a summary of the repo's own `docs/architecture.md`, which Claude Code updates as the source of truth each milestone; check there for anything more current than what's captured below.

All five services are real (EF Core + SQL Server where noted, Serilog → Seq, Swagger/OpenAPI, health checks at `/health` and `/health/ready`, buildable via `docker compose up` with the repo root as build context). Every list/POST endpoint returns a `.Contracts` DTO, never a `.Domain` entity.

**Inventory.Api** — own database (`InventoryDb`, own `inventory_svc` SQL login). `Product` and `StockReservation`/`StockReservationLine` entities, each with a SQL Server `ROWVERSION` concurrency token. Seeded from `/seed-data/zava-diy-products.seed.json` on Development startup. `GET /v1/products` (paged, `PagedResponse<ProductResponse>`), `GET /v1/products/{id}` (404 if missing), `POST /v1/reservations` (idempotent by OrderId — a retried call, including a retried *failure*, replays the original outcome rather than re-checking current stock; 200 Reserved, 422 InsufficientStock, 409 on a genuine concurrent conflict), `POST /v1/reservations/{id}/release` (compensation endpoint, no-op if already released).

**Shipping.Api** — own database (`ShippingDb`, own `shipping_svc` login). `Shipment` entity with a `ROWVERSION` token. `POST /v1/shipments` (idempotent by OrderId), `GET /v1/shipments/{orderId}`.

**LegacyErp.Adapter** — no database, deliberately no rich domain model. Persists to a local JSON-lines file (`data/legacy-order-records.jsonl`). `POST /erp/SubmitOrderRecord` (flat, old-style fields — `ORDR_ID`, `CUST_NM`, `TOT_AMT`, `ORDR_DT`, `STAT_CD`), deliberately **not** under `/v1` since it models a legacy system's own wire format, not ours.

**FakePaymentGateway** — no database; idempotency state in-memory (`ConcurrentDictionary` keyed by `Idempotency-Key`). `POST /v1/charges` (declines deterministically above $5,000, plus a random ~5% decline rate toggled via `PaymentGateway:RandomDeclinesEnabled`; logs only a masked card token), `POST /v1/charges/{id}/refund` (404 if the charge doesn't exist).

**FakeShippingCarrier** — no database, same in-memory idempotency pattern. `POST /v1/carrier/shipments` (returns tracking number + estimated delivery date).

---

## 7. As-built: Integration layer (Milestone 2)

**Integration.EventBus** (shared-building-blocks) — `IIntegrationEventBus.PublishAsync<T>` is the one call a producer uses; `CompositeIntegrationEventBus` is its only production registration, fanning that single call out to two independent legs: `ServiceBusIntegrationEventBus` sends via MassTransit's `ISendEndpointProvider` to the queue(s) `IServiceBusEventRouter` resolves for the event's type (`DefaultServiceBusEventRouter`: as built in Milestone 2, `OrderPlaced` → `order-placed-trigger`, `payment-queue`, `inventory-queue`, `shipping-queue`, narrowed in Milestone 3a to `order-placed-trigger` only — see section 8; `OrderCancelled` → `order-placed-trigger`) — when the caller's `DbContext` has MassTransit's EF Core outbox configured, these sends are captured into that outbox instead of hitting the network immediately. `EventGridIntegrationEventBus` writes an outbox row via the owning service's `IEventGridOutboxWriter` and never calls Event Grid directly; the owning service (Orders.Api) implements that interface against its own `DbContext` and runs the actual dispatcher. `OrderPlaced`/`OrderCancelled` (`Integration.EventBus.Events`) are the one wire contract genuinely shared across service boundaries, and only change additively per docs/coding-standards.md.

**Orders.Api** — own database (`OrdersDb`, own `orders_svc` login). `Order`/`OrderLineItem` entities; `Order` carries a `ROWVERSION` token and an `OrderStatus` (`Pending`, `PendingReview`, `InventoryReserved`, `PaymentCharged`, `Shipped`, `Completed`, `Failed`, `Compensated` — only `Pending` is reachable so far; the rest activate with the saga in Milestone 4+). `OrdersDbContext` also owns MassTransit's outbox tables (`InboxState`/`OutboxMessage`/`OutboxState`) and the hand-rolled `EventGridOutboxMessages` table, all created by the same `InitialCreate` migration. `POST /v1/orders` validates via a `ValidationBehavior` MediatR pipeline step, maps the request to an `Order`, publishes `OrderPlaced` via `CompositeIntegrationEventBus` (enqueuing both outboxes), and persists the `Order` row plus both outbox rows in one `SaveChangesAsync` call — nothing is sent over the network synchronously inside the request; MassTransit's bus-outbox delivery service and `EventGridOutboxDispatcher` (a polling `BackgroundService`) each deliver afterward, independently, once the transaction commits. `GET /v1/orders/{id}` returns 404 if missing. Protected by a basic OAuth2 client-credentials flow (`POST /connect/token`) representing the Experience layer's partner interfaces — a local, sample-scoped token issuer standing in for a real identity provider.

**MassTransit against the Service Bus emulator** — see section 2a above; the short version is that queues are declared in `Config.json`, mounted at `/ServiceBus_Emulator/ConfigFiles/Config.json` (the "no management API" finding recorded here in Milestone 2 was overturned in Milestone 3b), and MassTransit v8's custom-clients `Host(uri, ServiceBusClient, ServiceBusAdministrationClient)` overload plus a lowered entity-TTL default (both in `BuildingBlocks.Messaging` since Milestone 3a) is enough for send and receive to work unmodified.

---

## 8. As-built: Milestone 3a (messaging/auth groundwork)

Groundwork for the Processing-layer workers (3c/3d), not the workers themselves.

**`BuildingBlocks.Messaging`** now holds the Service Bus plumbing that was private to Orders.Api: `ServiceBusEmulatorSupport` (unchanged behavior), `AddServiceBusClients()`, `IServiceBusBusFactoryConfigurator.UseServiceBusEmulatorHost(context)`, and `ServiceBusHealthCheck`/`AddServiceBusQueueCheck(...)`. Orders.Api uses these and its own copies are gone. See section 2a.

**`BuildingBlocks.ServiceAuth` — a fifth shared project, deliberately.** The original layout (section 3) lists four shared-building-blocks projects. Service-to-service auth is needed on both sides of every worker call: the five APIs validate the key, and the four workers send it. It has no single owning service, which is exactly the shared-building-blocks criterion, so it gets its own project rather than being folded into Messaging (which is about Service Bus, not HTTP). Contents:

- Authentication scheme **`InternalApiKey`**: validates an `X-Internal-Api-Key` header against `InternalAuth:ApiKey`. Both values are SHA-256 hashed, then compared with `CryptographicOperations.FixedTimeEquals`, so timing reveals neither the key nor its length. A missing or wrong key gets a `401` ProblemDetails. The key is never logged.
- Authorization policy **`InternalService`** (`InternalServiceAuthDefaults.PolicyName`), which authenticates with that scheme only. `AddInternalServiceAuth()` registers the scheme and policy without touching the service's default scheme, so Orders.Api's partner `JwtBearer` stays the default.
- `InternalApiKeyHandler` (`DelegatingHandler`, wired via `IHttpClientBuilder.AddInternalApiKeyHandler()`): stamps the header on outbound calls, for the workers.
- Protected: Inventory.Api `POST /v1/reservations` and `POST /v1/reservations/{id}/release`, Shipping.Api `POST /v1/shipments`, FakePaymentGateway `POST /v1/charges` and `POST /v1/charges/{id}/refund`, FakeShippingCarrier `POST /v1/carrier/shipments`, and Orders.Api's new internal endpoint below. Read endpoints (`GET /v1/products`, `GET /v1/shipments/{orderId}`, ...) stay open for the Storefront.
- Key supply: user-secrets locally, and `INTERNAL_API_KEY` in the gitignored `infra/.env` for docker-compose (template: `infra/.env.example`). Compose refuses to start without it.
- **A real Azure deployment would replace this with managed identities**: each worker gets its own identity and requests Entra ID tokens for the target API, so there is no shared secret to distribute or rotate, and each caller is individually attributable. The shared key is local-dev scaffolding that keeps these endpoints from being wide open (docs/coding-standards.md, "Security hardening"). It is not a production pattern.

**Routing change.** `DefaultServiceBusEventRouter` now sends `OrderPlaced` **only** to `order-placed-trigger`. Milestone 2 fanned it out to all three command queues at once, which would let payment and shipping run before stock is reserved. The chain Inventory → `payment-queue` → `shipping-queue` is instead driven by the workers (3c/3d) sending explicit command messages as each step succeeds. All four queues remain in `Config.json` (see the `inventory-queue` note in section 2). *(Since Milestone 4 the saga drives the steps instead of the workers; section 1a.)*

**Contract fields (additive).**

- `Orders.Contracts.CreateOrderRequest` gains required `PaymentMethodToken` (a gateway reference, non-empty, max 64 chars) and `Shipping` (`ShippingDetails(RecipientName ≤ 200, Address ≤ 500)`). Required fields are acceptable here: it's a request DTO with no external consumers yet. `OrderResponse` gains `Shipping` (null only for pre-3a orders) and **never** exposes the payment token.
- `Order` gains nullable `PaymentMethodToken`, `RecipientName`, `ShippingAddress` (migration `AddPaymentAndShippingDetails`; nullable because pre-3a rows have none).
- `Integration.EventBus.Events.OrderPlaced` gains optional trailing `PaymentMethodToken`, `RecipientName`, `ShippingAddress` (all default `null`), per the additive-only event-versioning rule. A pre-3a payload still deserializes (unit-tested). The token is a gateway reference, not card data, but is still treated as sensitive. Logs only ever show `PaymentMethodTokenMasking.Mask(...)` (last 4, same rule as FakePaymentGateway), and `OrderPlaced.ToString()` is overridden so the compiler-generated record printer can't leak it.

**Internal status endpoint.** `PUT /v1/internal/orders/{id}/status` with body `UpdateOrderStatusRequest(Status, Reason?)`. It sits in its own `/v1/internal` route group requiring `InternalService`, alongside (not replacing) the partner group's `JwtBearer` `PartnerApi` policy; a partner token alone gets `401`. It runs via MediatR (`UpdateOrderStatusCommand`), and FluentValidation requires `Status` to be an `OrderStatus` *name*. Responses: `200` `OrderResponse`, `400` unparseable status, `401` missing or wrong key, `404` unknown order, `422` illegal transition, `409` on `DbUpdateConcurrencyException`. `Order.UpdateStatus` is replaced by `Order.TransitionTo(next)`, which enforces an explicit table:

| From | Allowed to |
|---|---|
| `Pending` | `InventoryReserved`, `PendingReview`, `Failed` |
| `InventoryReserved` | `PaymentCharged`, `Failed`, `Compensated` |
| `PaymentCharged` | `Shipped`, `Failed`, `Compensated` |
| `Shipped` | `Completed` |
| `PendingReview` | `Pending`, `Failed` |

Transitioning to the *current* status is an idempotent no-op: it writes nothing and leaves `RowVersion` unchanged, because a redelivered worker message must not fail. Anything else throws `InvalidOrderStatusTransitionException`, which maps to `422`. `Order.Status` is now init-only, so the table can't be bypassed with a plain assignment.

---

## 9. As-built: Milestone 3b

### Part 1: carry-overs from reviewing 3a

**No committed database credentials.** `infra/sql-init/init-databases.sql` now takes the three login passwords as sqlcmd scripting variables, passed with `-v` by the `sql-init` service. docker-compose requires `MSSQL_SA_PASSWORD`, `ORDERS_SVC_PASSWORD`, `INVENTORY_SVC_PASSWORD` and `SHIPPING_SVC_PASSWORD` from the gitignored `infra/.env` (`${VAR:?...}`, no fallback defaults), and builds each API's `ConnectionStrings__<X>Db` from them. The APIs' `appsettings.json` no longer carry connection strings. Each API fails fast after `Build()` with a message naming the `dotnet user-secrets set` command if its connection string is missing. The earlier values (the three service-login passwords and the compose `sa` fallback) are still in public git history. They were local-only demo credentials for containers that never left a developer machine, and have been changed rather than scrubbed from history. Any existing local SQL volume must be recreated (`docker compose -f infra/docker-compose.yml down -v`) because its logins still carry the old passwords. `SEQ_ADMIN_PASSWORD` still has a local-only fallback: it guards only the local Seq UI and was outside this change's scope.

**Pinned images and the management-API finding.** See section 2a: emulator 2.0.1 and `mssql/server:2022-CU27-ubuntu-22.04` are pinned in compose and in every Testcontainers fixture, the emulator's companion database moved from `azure-sql-edge` to that same `mssql/server` image, and runtime queue management was shown to work (a decisive round-trip test replaced the old diagnostic). `Config.json` remains the declared topology.

**Swagger shows the internal key.** `SwaggerGenOptions.AddInternalApiKeySecurity()` (in `BuildingBlocks.ServiceAuth`, opt-in so services without Swagger never load Swashbuckle) adds an apiKey definition for `X-Internal-Api-Key`. Its operation filter applies that definition only to endpoints whose authorization metadata names the `InternalService` policy, replacing the operation's requirements, so Orders.Api's internal route doesn't also advertise the partner Bearer scheme it would reject. Used by Orders.Api, Inventory.Api, Shipping.Api, FakePaymentGateway and FakeShippingCarrier. Orders.Api keeps its document-level Bearer definition for partner routes.

### Part 2: the fraud-check rule

**`Processing.Rules`, hand-rolled, no NRules.** One rule doesn't justify a rules engine: NRules brings a Rete network, its own fluent DSL and a session lifecycle to evaluate a single `if`. The rule is plain C#, unit-tested in isolation. If the rule set grows into many interacting rules, NRules (still referenced in `Directory.Packages.props`) is the upgrade path. The project is shared, so it references no service's Domain. Callers map to plain records.

- `FraudCheckInput(decimal TotalAmount, bool IsFirstOrder)` → `IFraudCheck.Evaluate` → `FraudCheckResult(bool RequiresReview, string? Reason)`.
- `FirstOrderHighValueRule`: flags when `IsFirstOrder` **and** `TotalAmount` is strictly greater than `FraudCheck:HighValueThreshold` (default `1000`; an order of exactly the threshold passes). Registered by `AddFraudChecks(IConfiguration)`.

**Wired into Orders.Api's `CreateOrderCommandHandler`.** `IsFirstOrder` is "no existing order for this `CustomerId`", checked before the new order is added. The check isn't serialized, so two concurrent first orders from one customer can both count as first. That's acceptable: the worst case is an extra review, never a skipped one. Orders.Api maps its `Order` to `FraudCheckInput` itself. A flagged order:

- is persisted as **`PendingReview`** (built as `Pending`, then `TransitionTo(PendingReview)`, an allowed edge) and logs a structured `OrderFlaggedForReview` warning (event id 3001) with the reason;
- publishes `OrderPlaced` with the new optional trailing **`RequiresReview = true`** (additive, per the versioning rule). `DefaultServiceBusEventRouter` returns **no queues** for it, and `ServiceBusIntegrationEventBus` treats an empty routing list as a no-op, so no MassTransit outbox row is written and fulfillment never starts. The Event Grid leg still publishes it, so notifications can say "received, under review";
- returns `201` with status `PendingReview`.

Tests: rule unit tests (above / at / below threshold, repeat customer, custom threshold) and Orders.Api integration tests. The flagged-order test asserts on the outbox tables inside an uncommitted transaction (deterministic, since delivered MassTransit rows are deleted), a normal order still reaches `order-placed-trigger`, and a second high-value order from the same customer isn't flagged.

**Out of scope for Milestone 3:** releasing a reviewed order (`PendingReview → Pending`, then publishing a fulfillment-starting event). There is a `TODO` in `CreateOrderCommandHandler`; until then a flagged order stays in `PendingReview`. *(Built in Milestone 4: `POST /v1/internal/orders/{id}/approve` and `/reject`, section 13.)*

---

## 10. As-built: Milestone 3c (Workers.Inventory)

*Superseded in part by Milestone 4 (section 13): Workers.Inventory no longer consumes `order-placed-trigger` or calls Orders.Api. It handles `ReserveInventory` and `ReleaseInventory` on `inventory-queue` and replies to the saga. The host, middleware, dead-lettering, HTTP resilience and the DLQ runbook below still apply; the runbook has Milestone 4 notes. The end-to-end checks at the end of this section include the Milestone 4 one.*

The first real worker, and the step that makes an order's status visibly progress: `Pending → InventoryReserved` (or `Failed`) within about a second of the order being placed, with no manual step.

**Host.** `services/workers-inventory/src/Workers.Inventory` uses the Web SDK with a minimal `WebApplication` host that maps **only** `/health` (liveness) and `/health/ready`. Readiness means the Service Bus connection (the shared `ServiceBusHealthCheck` on `order-placed-trigger`), MassTransit's own bus check, and Inventory.Api's and Orders.Api's `/health` being reachable (their liveness, not readiness, so one dependency's database blip doesn't cascade). Serilog goes to console and Seq with `Service = "Workers.Inventory"`. `HostOptions.ShutdownTimeout` is 30 s, so an in-flight message can finish. Every HTTP call gets `ConsumeContext.CancellationToken`, and if the consumer still can't finish, MassTransit abandons the lock and Service Bus redelivers.

**Messaging.** It uses MassTransit through `UseServiceBusEmulatorHost`, with an explicit `ReceiveEndpoint("order-placed-trigger")` (`ConfigureConsumeTopology = false`) hosting `OrderPlacedConsumer`. **This is a temporary stand-in:** the Milestone 4 saga takes over `order-placed-trigger`, and there's a TODO saying so in the code. The consumer's middleware lives in `OrderPlacedConsumerDefinition`, so the test harness runs the same pipeline. From outermost to innermost:

*(Milestone 3d: this middleware now lives in `BuildingBlocks.Messaging` and has a delayed-redelivery stage between the alert filter and the retry. See section 11. The list below is as built in 3c.)*

- `DeadLetterAlertFilter`;
- `UseMessageRetry`: 3 attempts in total, 200 ms then 400 ms apart. `NonTransientDownstreamException` (4xx other than 408, 409 and 429) is ignored, i.e. not retried;
- `UseInMemoryOutbox`: `ChargePayment` only leaves if the consumer completes.

Retry and outbox sit on the consumer's pipe, because with both on the endpoint, MassTransit put the retry outside the alert filter and the alert fired once per attempt.

**Dead-lettering: how it actually behaves** (read this before relying on `MaxDeliveryCount`):

- The endpoint calls `ConfigureDeadLetterQueueErrorTransport()` and `ConfigureDeadLetterQueueDeadLetterTransport()`, so poison messages go to the queue's **native `$DeadLetterQueue`**, never to MassTransit `_error`/`_skipped` queues.
- *(This describes 3c. Since Milestone 3d, "the in-process retries" below means "the in-process retries and then the delayed redeliveries". See section 11.)*
- MassTransit's error transport dead-letters a faulted message **immediately after the in-process retries**, not after `MaxDeliveryCount` redeliveries. A handled fault is therefore delivered once, and `DeliveryCount` stays at 1. `MaxDeliveryCount` (5, in `Config.json`) governs the other path: deliveries that never finish, such as a worker crash, a lost lock, or a shutdown abandon. After 5 of those, Service Bus dead-letters natively with `DeadLetterReason = MaxDeliveryCountExceeded`. Both paths end in the same DLQ.
- Because of that, the alertable **`MessageDeadLettered`** event (EventId 4001, logged at Error by `DeadLetterAlertFilter` with OrderId, queue, exception type, `DeliveryCount` and `MaxDeliveryCount`) fires **whenever a fault escapes the retries**, which is exactly when MassTransit dead-letters. It does not wait for `DeliveryCount ≥ MaxDeliveryCount`, because with this transport that condition would almost never be true at fault time. `Worker:MaxDeliveryCount` (default 5) is reported on the event, and a test asserts it matches `Config.json` and `appsettings.json`. A crash on the fifth delivery can't log anything, but it is still dead-lettered by Service Bus.
- Verified live: with Inventory.Api stopped, a new order's message was retried for about a minute, `MessageDeadLettered` was logged, and the message appeared on `order-placed-trigger/$DeadLetterQueue`. It carried MassTransit's `MT-Reason = fault`, `MT-Fault-ExceptionType`, `MT-Fault-Message` and `MT-Fault-StackTrace` application properties. That run also exposed the topic hang described in section 2a.

**DLQ runbook** (automated reprocessing is out of scope). *Updated in Milestone 3d, after following it to resubmit the two orders left in `Pending` by the 3c dead-letter check. It now covers all three worker queues, and step 3's claim that a dead-lettered message expires with its TTL was wrong.*

1. **Find it.** Look in Seq for `@EventId.Name = 'MessageDeadLettered'`, which since 3d fires only after the delayed redeliveries too. Or peek the dead-letter queue of the worker's queue (`order-placed-trigger`, `payment-queue` or `shipping-queue`, then `/$DeadLetterQueue`) with any Service Bus client pointed at the emulator. The management API works, see 2a. For messages MassTransit dead-lettered (`MT-Reason = fault`), read `MT-Fault-*`. For Service Bus-initiated ones, read `DeadLetterReason`/`DeadLetterErrorDescription` (for example `MaxDeliveryCountExceeded`). Messages dead-lettered before the 3c `PublishFaults` fix can carry no MassTransit headers at all.
2. **Decide.** A transient cause that has since been fixed (a downstream API was down) → resubmit. Every step is idempotent: the reservation is keyed by OrderId, the charge by `Idempotency-Key` = OrderId, the shipment by OrderId and the carrier booking by ShipmentId. Same-status updates are no-ops, and `ChargePayment`'s and `ArrangeShipment`'s CommandIds are deterministic. A non-transient cause (bad data, a 4xx) → fix the data or discard, and consider failing the order through `PUT /v1/internal/orders/{id}/status`.
   - **Since Milestone 4b, resubmitting a saga command is safe by construction.** Every message on `inventory-queue`, `payment-queue` and `shipping-queue` is a command from the saga, keyed by OrderId. Once the saga has compensated an order, every compensation has left a record that refuses later work (section 14): a resubmitted `ReserveInventory` gets the released reservation or the `Cancelled` tombstone back (`AlreadyCancelled`, nothing reserved), a `ChargePayment` gets the refunded charge or the `Voided` tombstone (nothing charged), and an `ArrangeShipment` gets the cancelled shipment or its tombstone (nothing created or booked). The worker replies `AlreadyCompensated` and the relay drops the reply, because the saga has finished. A compensation (`ReleaseInventory`, `RefundPayment`, `CancelShipment`) is always safe to resubmit; for an order the saga left `Failed` after `CompensationFailed`, that is the fix.
   - **Expired forward commands should be discarded.** Since Milestone 4b a forward command expires with its step's reply timeout and the command queues dead-letter it on expiry (`DeadLetterReason = TTLExpiredException`, section 2a): the saga had stopped waiting for it by then, and resubmitting it could only be refused.
   - `order-placed-trigger` and `fulfillment-replies` are consumed by the orchestrator's Service Bus-triggered functions, which dead-letter natively after `MaxDeliveryCount` (5) failed deliveries (`DeadLetterReason = MaxDeliveryCountExceeded`, no `MT-*` properties). On `order-placed-trigger` resubmitting is safe: the starter never starts a second saga for an order. On `fulfillment-replies` a resubmitted reply reaches the saga only if it is still waiting for it, and is dropped otherwise.
3. **Resubmit** by receiving from the DLQ (peek-lock), sending a new message with the same body and application properties to **the queue it was dead-lettered from**, then completing the DLQ copy. Verified in 3d with exactly that (body and application properties only). MassTransit falls back to its default content type, so `ContentType` doesn't have to be copied, though copying it and `CorrelationId` does no harm. The copied properties still describe the old failure (`DeadLetterReason`, `MT-Reason`, `MT-Fault-*`); they're harmless to MassTransit. **Remove `MT-Redelivery-Count` if present**: MassTransit counts delayed redeliveries from it, so a message that had used them all up would otherwise get none on its next failure.
4. **Don't leave it there expecting it to expire.** Dead-lettered messages don't expire with their TTL. The two 3c messages were still in the DLQ about 19 hours past their `ExpiresAt` (55 minutes after enqueue). A DLQ copy stays until it's received and completed, or until the emulator's state is reset.
5. **`OrderStatusUpdateFailed` (Milestone 4b): the saga couldn't set an order's status and has failed.** Seq: `@EventId.Name = 'OrderStatusUpdateFailed'`; it names the OrderId and the status the saga was setting. The instance shows `Failed` in the status endpoint (section 13), and the order is still in its previous status.
   1. Fix the cause first: Orders.Api must answer `PUT /v1/internal/orders/{id}/status` again (it was down, or kept failing for every retry, about 5 attempts over a few minutes).
   2. Read the instance's history to see how far the saga got: the last `EventRaised` reply and the last completed `UpdateOrderStatus` tell you which step's status was being set.
   3. If the failed status was a step's *success* (`InventoryReserved`, `PaymentCharged`, `Shipped`, or `Completed`), the saga stopped right after that step, before sending the next command. Either finish the order by hand, if the remaining steps no longer matter (for `Completed` after `Shipped`, just set it), or undo what was done: resubmit `ReleaseInventory`, `RefundPayment` and, if a shipment was arranged, `CancelShipment` for the OrderId (each is idempotent and leaves a tombstone, so it is safe whatever happened), then set `Compensated` (or `Failed` from `Pending`).
   4. If it was a final status (`Compensated` or `Failed`), the compensations already ran: set that status by hand.
   5. Set statuses with `PUT /v1/internal/orders/{id}/status` and the internal key; the transition table still applies (a `422` means the order is already past that point). Don't restart the instance: a fresh run would resend commands the tombstones now refuse, and could only fail.

**Outbound HTTP.** Typed clients `InventoryApiClient` and `OrdersApiClient` get their base URLs from `InventoryApi:BaseUrl`/`OrdersApi:BaseUrl`. Each client has two handlers. The outer one is Microsoft.Extensions.Http.Resilience's `AddStandardResilienceHandler` (Polly v8), configured explicitly from `DownstreamHttp:Resilience` rather than left at defaults:

- total timeout 30 s, per-attempt timeout 5 s;
- connect timeout 2 s on the primary `SocketsHttpHandler` (`DownstreamHttp:ConnectTimeout`, added in Milestone 3e, see the end-to-end check at the end of this section);
- 3 retries, exponential with jitter, from 500 ms;
- circuit breaker: 50% failures over 30 s, minimum 10 requests, 15 s break.

The inner one is `InternalApiKeyHandler`, so every attempt carries `X-Internal-Api-Key`. This stacks with the message retry: at most 3 × 4 HTTP attempts per delivery, and the breaker cuts that short.

**`OrderPlacedConsumer`** runs inside a log scope carrying `OrderId` and `CorrelationId`:

- `RequiresReview` → warn (`OrderSkippedPendingReview`) and acknowledge. This is defense in depth, since 3b's routing never sends such orders here.
- Missing payment or shipping details (only possible on a pre-3a event) → mark the order `Failed`, reserve nothing.
- Otherwise `POST /v1/reservations`:
  - `Reserved` → `PUT …/status InventoryReserved`, then send `ChargePayment` to `queue:payment-queue` with `CorrelationId = OrderId`.
  - `InsufficientStock` → `PUT …/status Failed` with the reservation's message as `Reason`; nothing is sent.
- A status update answering `422` means a later step already moved the order on. It's logged at Information (`StepAlreadyDone`) and acknowledged, not retried, and nothing is re-sent.

**`ChargePayment`** (`Integration.EventBus.Commands`, marker `IIntegrationCommand`) is a *command*, sent to the one named queue `payment-queue` rather than published. It is deliberately "fat" (OrderId, Amount, PaymentMethodToken, RecipientName, ShippingAddress), because the payment worker can't get the token back from Orders.Api. Its `ToString()` masks the token, and it follows the same additive-only versioning rule as events. `CommandId` is derived deterministically from the OrderId, so a redelivery that re-sends it (the order is still `InventoryReserved`, so the status update is a no-op) produces an identical copy that the payment step can deduplicate.

**`payment-queue` has no consumer until Milestone 3d** *(Workers.Payment consumes it since 3d, see section 11)*. `ChargePayment` commands simply accumulate there and expire after the queue's 55-minute TTL. `Config.json` is unchanged.

**Compose.** The `workers-inventory` service (port 5107 → 8080) depends on `inventory-api` and `orders-api` being *healthy*, and on `servicebus-emulator` being *started*: the emulator image has no shell for a healthcheck, and Orders.Api's readiness already probes Service Bus. It takes the Service Bus connection strings, both base URLs, `InternalAuth__ApiKey` and Seq from the environment, and its healthcheck is `/health/ready`. `SEQ_ADMIN_PASSWORD` is now required too (no committed default). Seq has a named `seq-data` volume: its first-run password only applies to an empty volume, and the image's anonymous volume had silently survived container recreation. Seq also makes you choose a new admin password at the first UI login.

**Manual end-to-end check** (repeatable; last run 2026-09-30 against the compose stack):

1. Get a partner token: `POST http://localhost:5106/connect/token` (`grant_type=client_credentials`, `client_id=partner-storefront`, `client_secret=` your `PARTNER_CLIENT_SECRET` from `infra/.env`; until Milestone 5 it was a committed `local-dev-secret-1`, section 15). Pick a product with stock from `GET http://localhost:5101/v1/products`.
2. `POST http://localhost:5106/v1/orders` (Bearer token) for 2 units at the product's price, with any `paymentMethodToken` and `shipping`. The response says `Pending`.
3. Within a few seconds, `GET /v1/orders/{id}` says **`InventoryReserved`**, and `GET http://localhost:5101/v1/products/{productId}` shows `stockLevel` down by 2. (Observed: about 1 s, 74 → 72.)
4. Peek `payment-queue`: exactly one `ChargePayment` for that order (`messageType urn:message:Integration.EventBus.Commands:ChargePayment`, `correlationId` = OrderId, amount = order total). The token is in full on the wire; masking applies to logs only.
5. In Seq (http://localhost:8080), `OrderId = '<id>'` returns the events from both services in order: Orders.Api's "placed" and "moved from Pending to InventoryReserved", and Workers.Inventory's "Reserved stock … sent ChargePayment".
6. Order more units than exist (e.g. 100000) → the order becomes **`Failed`** with reason "Insufficient stock for one or more lines.", and stock is unchanged.
7. A new customer's first order over 1000 (e.g. 1 × 1500) → created as **`PendingReview`**, stays there, stock is unchanged, and Workers.Inventory logs nothing for that OrderId (it never receives the message).
8. Optional, the dead-letter path: `docker stop mesh-loom-inventory-api`, place an order, and wait about a minute. *(Since Milestone 3d, dead-lettering waits for the delayed redeliveries too, about 7.5 minutes.)* Workers.Inventory logs `MessageDeadLettered` and the message is on `order-placed-trigger/$DeadLetterQueue`. Then `docker start mesh-loom-inventory-api`. The order stays `Pending` until the message is resubmitted (see the runbook).

**Milestone 3d end-to-end check** (repeatable; run 2026-10-01 against the compose stack, with `workers-payment` and `workers-shipping` added and `fake-payment-gateway`, `shipping-api` and `workers-inventory` rebuilt; the emulator kept running, so its DLQ still held the two 3c messages). Token and product lookup as in steps 1–2 above. Every order uses `paymentMethodToken` `pm_e2e_visa_4242424242424242`.

1. **The whole chain on its own.** A new customer's order for 2 × 7.00 (Aerosol Primer Spray, stock 71) went `Pending` → `InventoryReserved` (0.9 s) → `PaymentCharged` (1.4 s) → **`Shipped`** (3.2 s) with no manual step. `GET http://localhost:5102/v1/shipments/{orderId}` returned the shipment with `trackingNumber` `FSC348467476739` and `estimatedDeliveryDate` `2026-10-04`, and stock dropped 71 → 69. Workers.Payment logged `card ************************4242`. Across all three workers' logs, the full token appears 0 times (`docker logs mesh-loom-workers-<name> | grep -c <token>`).
2. **Declined: Failed, and the reservation stays held (the documented Milestone 3 gap).** First a small order for a new customer (it shipped), which makes the customer a returning one. Then the same customer orders 62 × 82.00 = **5084.00** (Angle Grinder, stock 78). The fraud check doesn't flag it (not a first order), inventory reserves it, and the gateway declines it, because amounts over 5000 always decline and random declines are off in compose. The order ends **`Failed`**. Orders.Api logs `moved from InventoryReserved to Failed. Reason: Amount exceeds the gateway's ¤5,000 limit.` (the `¤` is FakePaymentGateway's `C0` format in the container's invariant culture). *Fixed in Milestone 3e: amounts are now formatted culture-invariantly with an explicit currency code, so the reason reads `Amount 5084.00 USD exceeds the gateway's 5000.00 USD limit.`, and `DeclineReasonTests` pins that text under invariant, en-US and de-DE cultures.* Stock stays at **16 (78 − 62)**: the reservation is not released until the Milestone 4 saga compensates. Nothing is sent to `shipping-queue`.
3. **An Inventory.Api outage doesn't dead-letter orders (1b).** `docker stop mesh-loom-inventory-api`, place an order, and `docker start` it later. Two runs:
   - **45 s outage:** the order completed (`Shipped` 3.5 s after Inventory.Api was back) and nothing was dead-lettered. It was absorbed by the first delivery's **in-process** retries, though: with the container stopped, DNS lookups for `inventory-api` often hang until the 5 s attempt timeout, stretching the in-process stage to about a minute. So this run doesn't exercise delayed redelivery.
   - **Re-run in Milestone 3e, after the connect-timeout fix (see below):** a 50 s outage (stopped at 15:04:32, restarted at 15:05:22; the restart was meant for 45 s, but the peeks in between took longer) now **does** go through delayed redelivery. The first delivery's in-process stage took **30 s** (12 HTTP attempts of 2.0 s each, plus backoff). At 15:05:03 it was replaced by a copy with `State = Scheduled`, **`MT-Redelivery-Count = 1`**, due at 15:05:33. That copy reserved, charged and **shipped** the order (stock 62 → 60), and the DLQ stayed empty.
   - **105 s outage**, which does: peeking `order-placed-trigger` every 15 s showed the original delivery being retried in-process until about 60 s. Then it was replaced by a copy with **`State = Scheduled`**, **`MT-Redelivery-Count = 1`**, scheduled 30 s later, on the same queue. At its time it became active, Inventory.Api came back during its in-process retries, and the order reserved stock and went on to **`Shipped`**. No `MessageDeadLettered` was logged, and the DLQ held only the two 3c messages.
   - **Why the in-process stage is now 30 s, not a minute (Milestone 3e).** `AddDownstreamApiClient` gives every typed client's `SocketsHttpHandler` an explicit **`ConnectTimeout`** (`DownstreamHttp:ConnectTimeout`, set to 2 s in each worker's `appsettings.json`, default 2 s), so connection setup (DNS lookup plus TCP connect) fails before the 5 s attempt timeout. It has to be shorter than the attempt timeout: at 5 s it would never fire first. Two things were measured on the compose stack. A lookup of a stopped container's name is forwarded by Docker's embedded DNS to the host resolver and fails in 2.3–2.5 s (`getent hosts` and `curl` from a worker container). And `ConnectTimeout` on its own didn't help much: the handler reported the timeout only once the lookup returned, about 3.9 s per attempt (51 s for the whole stage in the first re-run), because getaddrinfo can't be cancelled. The handler's `ConnectCallback` therefore abandons the pending connect, lookup included, as soon as the connect-timeout token fires. After that change every attempt failed at 2.0 s. A test checks that the worker clients get a `SocketsHttpHandler` with the configured timeout and that it's below the attempt timeout.
4. **The DLQ runbook, followed for the two orders stuck in `Pending` since the 3c check** (`b35044d1…`, `DeadLetterReason = MaxDeliveryCountExceeded` from the topic-hang era, and `85e14084…`, `MT-Reason = fault`, `SocketException: Name or service not known`). Both causes were transient (Inventory.Api had been stopped), so both were resubmitted per step 3, re-sending body and application properties to `order-placed-trigger` and completing the DLQ copies. Both went **`Pending` → `Shipped`** within a second (reserved, charged, shipped with tracking numbers), and the DLQ was empty afterwards. This run found two errors in the runbook, both now fixed (see above): dead-lettered messages don't expire with their TTL, and the steps named only `order-placed-trigger`. It also added the `MT-Redelivery-Count` note.

**Milestone 3e end-to-end check** (run 2026-10-01 against the compose stack, with `orders-api` rebuilt, `workers-notification` added, and the Event Grid emulator and analytics sink on their pinned images). Token and product lookup as in steps 1–2 of the 3c check. Every order uses `paymentMethodToken` `pm_e2e_visa_4242424242424242`, recipient `E2E Tester` and address `1 Secret Lane, Springfield`.

1. **A normal order notifies and still ships.** A new customer's order for 2 × 7.00 was placed at 15:49:54.7. Workers.Notification logged `CustomerNotified: customer cust-3e-normal-23321 notified about order 8476b912… with template order-received (14.0, 1 line(s))` **2.2 s** later; most of that is the outbox dispatcher's 2 s poll. The order went on to **`Shipped`** through the Service Bus chain as before.
2. **A flagged first order over 1000 gets the review notification and nothing else.** A new customer's 9 × 122.00 = 1098.00 was created as **`PendingReview`**, and Workers.Notification logged `CustomerNotified … with template order-under-review (1098.0, 1 line(s))`. `order-placed-trigger` was empty afterwards, and Workers.Inventory, Workers.Payment and Workers.Shipping logged nothing for that OrderId.
3. **The analytics sink receives the same CloudEvents, minimized.** For both orders `docker logs mesh-loom-analytics-sink` shows the pushed CloudEvent: `type MeshLoom.Orders.OrderPlaced.v1`, `source /services/orders-api`, `subject orders/<OrderId>`, `datacontenttype application/json`, and data `{"orderId", "customerId", "totalAmount", "itemCount", "requiresReview", "occurredAtUtc"}`. The token, the recipient name and the address each appear **0** times in those bodies, and the token appears 0 times in Workers.Notification's log.
4. **The notifications subscription holds events while the worker is down.** `docker stop mesh-loom-workers-notification` (15:50:26; it stopped at once, with nothing in flight). An order placed at 15:50:32 shipped in the meantime. After `docker start` at 15:50:53, `CustomerNotified … order-received` for it was logged at **15:50:54**.
5. **Emulator caveat, demonstrated: a restart loses waiting events.** With the worker stopped again, an order was placed (15:51:06) and `docker restart mesh-loom-eventgrid` (15:51:13) was run before the worker was started. Its notification **never came**: the event was in the emulator's memory only. The order still shipped, because Service Bus is unaffected. Real Event Grid keeps undelivered events for the topic's retention period. Locally, the only remedy is to republish (not automated; the outbox row is already marked dispatched).
6. **Event Grid unreachable: backoff, not a hot loop.** With the emulator stopped for 50 s, Workers.Notification logged `ReceiveFailed` with `retrying in 00:00:01`, then `00:00:02`, then `00:00:04`. Each failed receive itself took 12–15 s, because the SDK's own 3 retries run before the loop's backoff. `/health/ready` answered `503`. After `docker start mesh-loom-eventgrid`, readiness returned to `200`, and the next order was notified 1 s after it was placed.

**Milestone 4 end-to-end check** (repeatable; run 2026-10-03 against the compose stack, after `docker compose -f infra/docker-compose.yml up -d --build` of `orders-api`, `inventory-api`, `fake-payment-gateway`, `fake-shipping-carrier`, the three Service Bus workers and `order-fulfillment-orchestrator`, with `azurite` added in part 1 and the Service Bus emulator restarted once for `fulfillment-replies`). Token and product lookup as in steps 1–2 of the 3c check. Every order uses `paymentMethodToken` `pm_e2e_visa_4242424242424242`.

The two checks that matter most are also automated: `MESHLOOM_E2E=1 ./build-all.sh`, with the stack up, runs `FulfillmentSagaEndToEndTests` (category `E2E`; skipped otherwise). The internal key comes from `MESHLOOM_E2E_INTERNAL_API_KEY` or `infra/.env`.

1. **A normal order ends `Completed`.** A new customer's 2 × 20.00 went `Pending` → `InventoryReserved` → `PaymentCharged` → **`Completed`** in about 4 s with no manual step (the poll can miss the short-lived `Shipped`). `GET http://localhost:5102/v1/shipments/{orderId}` returned tracking number `FSC684974696759`; stock dropped 4 → 2.
2. **A decline ends `Compensated` with the stock back.** First a small order for a new customer (it completed), making the customer a returning one. Then 19 × 275.00 = **5225.00** (Compound Miter Saw, stock 68): reserved, declined (`Amount 5225.00 USD exceeds the gateway's 5000.00 USD limit.`), released, **`Compensated`** within a second. Stock **68 → 68**, and `GET /v1/reservations?orderId=` (internal key) shows the reservation `Released`. The logs, by service: Workers.Inventory `Reserved stock … replied InventoryReserved`, Workers.Payment `… was declined …; replied PaymentDeclined`, Workers.Inventory `Released reservation … (stock returned: True)`, Orders.Api `moved from InventoryReserved to Compensated. Reason: Amount 5225.00 USD exceeds …`. No shipment exists.
3. **A shipping failure refunds and releases.** `SHIPPING_CARRIER_REJECT_ALL=true docker compose -f infra/docker-compose.yml up -d fake-shipping-carrier` (the switch from part 2). A 2 × 20.00 order was reserved and charged, the carrier rejected it, and the saga refunded and released: **`Compensated`**, stock 53 → 53, and `GET http://localhost:5104/v1/charges?orderId=` (internal key) shows the charge with status `2` (`Refunded`). The Shipping.Api shipment remains, without a tracking number. `docker compose … up -d fake-shipping-carrier` without the variable turns the switch off again.
4. **A flagged order completes after approval.** A new customer's 6 × 275.00 = 1650.00 was created as `PendingReview` and stayed there. `POST http://localhost:5106/v1/internal/orders/{id}/approve` (internal key, body `{"reason":"Verified with the customer."}`) answered `Pending`, and the order went on to **`Completed`** with a tracking number.
5. **An orchestrator restart mid-saga resumes from history.** `docker stop mesh-loom-workers-payment`, then an order: it reached `InventoryReserved` and the saga waited for `PaymentResult` (its `ChargePayment` sat on `payment-queue`). `docker kill mesh-loom-order-fulfillment-orchestrator` (14:34:20 UTC), then `docker start mesh-loom-workers-payment`: it charged the order and sent `PaymentCharged` to `fulfillment-replies` at 14:34:22, while no orchestrator was running; the order stayed `InventoryReserved`. `docker start mesh-loom-order-fulfillment-orchestrator` at 14:34:31: the relay picked the reply up, the instance replayed its history and carried on, `PaymentCharged` at 14:34:35 and **`Completed`** at 14:34:37. Its history (`…/runtime/webhooks/durabletask/instances/{orderId}?showHistory=true&code=<system key>`, section 13) shows `TimerCreated` at 14:34:19.707 and the `PaymentResult` `EventRaised` at 14:34:35.057, 15 s later, across the restart. Without the key the endpoint answers `401`.

**Milestone 4b end-to-end check** (2026-10-04, against the compose stack after rebuilding the changed services; the emulator restarted for `Config.json`'s dead-lettering setting). Automated in `StaleCommandEndToEndTests` (category `E2E`), which recreate the orchestrator with 20 s payment and inventory timeouts and restore the defaults afterwards:

1. **A stale `ChargePayment` is refused.** With Workers.Payment stopped, an order reached `InventoryReserved`; the test took its `ChargePayment` off `payment-queue` (standing in for a command stuck in redelivery or dead-lettered) and started the worker. The payment step timed out after 20 s; `RefundPayment` found no charge (`0 charge(s) refunded, never charged, so the order was voided`) and the order ended **`Compensated`** with stock unchanged. The held `ChargePayment` was then resubmitted with its body and application properties: Workers.Payment consumed it and logged `Charge for order … refused: the order was already compensated (Voided); replied PaymentDeclined (AlreadyCompensated)`. FakePaymentGateway holds only the `Voided` record for the order, no approved charge, and the stock is still unchanged.
2. **A stale `ReserveInventory` is refused.** The same with Workers.Inventory stopped: the inventory step timed out, `ReleaseInventory` recorded a tombstone (`had no reservation; recorded a cancellation tombstone`), the order ended **`Failed`**, and the resubmitted `ReserveInventory` was logged `refused: the order was already compensated`. `GET /v1/reservations?orderId=` shows the reservation as `AlreadyCancelled` with no lines; stock unchanged.
3. **A shipping failure cancels the shipment** (by hand, `SHIPPING_CARRIER_REJECT_ALL=true`): charged, rejected by the carrier, then refunded, released and cancelled: **`Compensated`**, stock 52 → 52, `GET /v1/shipments/{orderId}` shows status **`Cancelled`**, and Workers.Shipping logged `Cancelled shipment … and its carrier booking …`.
4. **The token is out of the history** (by hand): a normal order **`Completed`** with the charge using the fetched token (`card ****…4242`), and its full history (`showHistory`, `showHistoryOutput`, `showInput`) contains the token 0 times (the recipient name twice).
5. **The purge works on Azurite** (by hand): with `FULFILLMENT_HISTORY_RETENTION=00:02:00`, `POST /admin/functions/PurgeSagaHistory` (master key) logged `SagaHistoryPurged: purged 18 finished saga instance(s) created before …`, and the status endpoint answered `404` for a purged Milestone 4 instance afterwards.

---

## 11. As-built: Milestone 3d (Workers.Payment, Workers.Shipping)

*Superseded in part by Milestone 4 (section 13): neither worker calls Orders.Api or sends the next command any more. Workers.Payment answers `ChargePayment` with a reply and also handles `RefundPayment`; Workers.Shipping replies after recording the carrier details instead of marking the order `Shipped`. Part 1's shared plumbing stands, extended for two consumers per endpoint.*

### Part 1: shared worker plumbing, delayed redelivery, outbox test

**Shared plumbing in `BuildingBlocks.Messaging/Workers`** (namespace `BuildingBlocks.Messaging.Workers`), extracted from Workers.Inventory so Payment and Shipping don't copy it:

- `consumerConfigurator.UseWorkerPipeline(...)`, called from each consumer definition so the Service Bus endpoint and the test harness run the same middleware. It sets `PublishFaults = false` and adds `DeadLetterAlertFilter`, delayed redelivery, message retry and the in-memory outbox. `NonTransientDownstreamException` (a 4xx other than 408/409/429) skips both retry stages. The definition passes a function that extracts the OrderId the alert reports.
- `cfg.WorkerReceiveEndpoint<TConsumer>(context, queue)`: the Service Bus-only half (`ConfigureConsumeTopology = false`, native dead-letter error and dead-letter transports).
- `builder.AddWorkerHost(serviceName)` (Serilog to console and Seq, `HostOptions.ShutdownTimeout` of 30 s, Service Bus clients) and `app.MapWorkerHealthEndpoints()` (`/health` and `/health/ready` only).
- `services.AddDownstreamApiClient<TClient>(baseUrlKey, configuration)`: a typed client with `AddStandardResilienceHandler` (from `DownstreamHttp:Resilience`) outside `InternalApiKeyHandler`. `AddDownstreamApiCheck(...)` adds the matching readiness check. `DownstreamResponse.ThrowIfFailed` holds the transient/non-transient classification.
- `WorkerEndpointOptions` (section `Worker`): `MaxDeliveryCount` and `DelayedRedeliveryIntervals`. Each worker's `WorkerOptions` derives from it and adds its queue name. `MessagingLogEvents` holds the shared EventIds (`MessageDeadLettered` 4001, `StepAlreadyDone` 4003).

The project now has a `FrameworkReference` to ASP.NET Core (for the health endpoints) and references `BuildingBlocks.ServiceAuth` and Microsoft.Extensions.Http.Resilience. Its only consumers are ASP.NET Core hosts (Orders.Api and the workers), and Orders.Api already referenced ServiceAuth, so no ASP.NET types reach a project that didn't already have them. Workers.Inventory switched over with no behavior change: its 13 tests passed with their `.cs` files untouched. The one test-project change was `<Using Include="BuildingBlocks.Messaging.Workers" />`, because `NonTransientDownstreamException` changed namespace.

**Delayed redelivery: a second, slower retry stage.** Before this, a failure that outlived the in-process retries went straight to the dead-letter queue. That window is short: a few seconds when the API refuses connections, about a minute when each attempt runs into the 5 s attempt timeout, as happens with a stopped compose container whose DNS lookups hang. Any outage longer than that dead-lettered every order placed during it. The emulator holds scheduled messages correctly (section 2a), so the pipeline now has MassTransit's `UseDelayedRedelivery` outside the in-process retry. The intervals default to **30 s, 2 min, 5 min**. They're configurable (`Worker:DelayedRedeliveryIntervals`), are set explicitly in each worker's `appsettings.json`, and a test binds that file and checks them. Each redelivery re-sends the message to the **same queue** as a Service Bus scheduled message and completes the current delivery. No topic or separate scheduler is involved, no lock is held while waiting, and every redelivery gets a fresh round of in-process retries. Effects:

- `MessageDeadLettered` fires only when both stages are exhausted (about 7.5 minutes of retrying with the defaults). Its message now says how many delayed redeliveries happened (`{RedeliveryCount}`, from the `MT-Redelivery-Count` header).
- A non-transient failure (`NonTransientDownstreamException`) still dead-letters immediately, without redelivery.
- Each redelivered copy is a new Service Bus message, so its `DeliveryCount` starts at 1 again. `MaxDeliveryCount` still covers deliveries that never finish (a crash or a lost lock).
- In the worst case, the in-process retry can outlast the queues' 1-minute `LockDuration` (3 attempts × the 30 s total HTTP timeout). MassTransit renews the lock automatically, by default for up to 5 minutes.

Tests (harness, intervals shrunk to 100 ms): a persistent 503 is retried by every delivery, (1 + 3 redeliveries) × 3 attempts × 4 HTTP tries, and alerts exactly once, reporting 3 redeliveries. A 503 that lasts through the whole first delivery and then clears succeeds on the first redelivery: it sends one `ChargePayment` and logs no `MessageDeadLettered`.

**The in-memory outbox test now proves something.** The old `StatusUpdateFailsAfterReservation_NoChargePaymentLeavesTheOutbox` passed trivially, because the status update threw before the consumer ever reached `Send`. It's kept, renamed to what it really checks (`StatusUpdateFailsAfterReservation_ConsumerFaultsBeforeEverSendingChargePayment`). The new `FaultAfterTheSend_InMemoryOutboxDiscardsChargePayment` puts a test-only `ThrowAfterConsumeFilter` innermost on the consumer pipe, inside the outbox. The filter lets the consumer complete, including `Send(ChargePayment)`, and then throws. The test asserts that the consumer completed on every attempt and that no `ChargePayment` reached the harness. With `UseInMemoryOutbox` commented out, it fails with one leaked `ChargePayment` per attempt (checked once by hand).

### Part 2: Workers.Payment

**`ArrangeShipment`** (`Integration.EventBus.Commands`): `ArrangeShipment(CommandId, OrderId, RecipientName, ShippingAddress)`, a send-only command to the one named queue `shipping-queue`, with the same additive-only versioning rule as events. `CommandId` is derived deterministically from the OrderId the same way as `ChargePayment`'s (MD5 of `"ArrangeShipment:<OrderId>"`, `ChargePaymentConsumer.ArrangeShipmentCommandId`), so a re-sent copy is identical. It carries no payment data.

**Host and endpoint.** `services/workers-payment` has the same shape as Workers.Inventory, built entirely from the shared plumbing (part 1): `AddWorkerHost("Workers.Payment")`, `WorkerReceiveEndpoint<ChargePaymentConsumer>` on **`payment-queue`**, and `ChargePaymentConsumerDefinition` applying `UseWorkerPipeline`. Readiness checks Service Bus (`payment-queue`), the bus, and FakePaymentGateway's and Orders.Api's `/health`. Typed clients `PaymentGatewayClient` (`PaymentGateway:BaseUrl`) and `OrdersApiClient` (`OrdersApi:BaseUrl`) use `AddDownstreamApiClient`, with the same explicit `DownstreamHttp:Resilience` settings as Workers.Inventory.

**`ChargePaymentConsumer`** runs inside a log scope carrying `OrderId` and `CorrelationId`:

- `POST /v1/charges` with `ChargeRequest(OrderId, Amount, CardToken = PaymentMethodToken)` and **`Idempotency-Key` = OrderId**, so a redelivery (or an HTTP retry) replays the gateway's original answer instead of charging twice.
- `Approved` → `PUT …/status PaymentCharged`, then send `ArrangeShipment` to `queue:shipping-queue` with `CorrelationId = OrderId`, through the in-memory outbox.
- `Declined` → `PUT …/status Failed` with the gateway's `DeclineReason` as `Reason`. Nothing is sent.
- **No compensation in Milestone 3: a declined order strands its reserved stock until Milestone 4.** The reservation made by Workers.Inventory stays held. There is a `TODO(Milestone 4)` in the consumer: the saga releases it (`POST /v1/reservations/{id}/release`) as the compensating step.
- A status update answering `422` means a later step already moved the order on. It's logged as `StepAlreadyDone` and acknowledged, and nothing is sent (same rule as Inventory).
- Any other charge status is a `NonTransientDownstreamException` (dead-lettered without retries).
- The token: logs only ever show `PaymentMethodTokenMasking.Mask(...)` (last 4). The full token goes only into the gateway request body. A test drives every logging path (approve, decline, 422, dead-letter with its exception) with all categories captured at Debug, including MassTransit's, and asserts that neither the full token nor its unmasked prefix appears in any message, exception or scope value. A mutation check (logging the raw token on the decline path) makes it fail.

**FakePaymentGateway in compose** runs with `PaymentGateway__RandomDeclinesEnabled=false`, so demos are deterministic. Amounts over 5000 are still always declined.

**Compose.** `workers-payment` (port 5108 → 8080, `Dockerfile` with the repo root as build context) depends on `fake-payment-gateway` and `orders-api` being *healthy* and `servicebus-emulator` being *started* (it has no healthcheck, see section 10). Its healthcheck is `/health/ready`.

**Tests** (`Workers.Payment.Tests`, harness plus stub handlers, mirroring Workers.Inventory's): approved → `PaymentCharged` and exactly one `ArrangeShipment` (destination, CorrelationId, deterministic CommandId, fields, `Idempotency-Key`, API key, request body); declined → `Failed` with the reason and no send; 422 → acknowledged, no send, no fault; the same message twice → the same `Idempotency-Key` both times and no fault; 503 twice then 200 is absorbed (same key on every attempt); a hanging gateway times out per attempt; a persistent 503 dead-letters once after the retries and redeliveries; a failure that clears after the first redelivery succeeds; a 400 is neither retried nor redelivered; a fault after the send leaks no `ArrangeShipment`; the log scope carries the OrderId; the token never appears in logs; `MaxDeliveryCount` and the redelivery intervals match `Config.json` and `appsettings.json`. The stub handler, capturing logger (now recording scopes too) and shrunk settings are in `services/shared-building-blocks/tests/WorkerTestSupport.cs`, linked into each new worker test project the way `TestImages.cs` is.

### Part 3: Workers.Shipping

**Tracking numbers live in Shipping.Api.** `Shipment` gains nullable `TrackingNumber` (max 64) and `EstimatedDeliveryDate` (`date`). They're nullable because shipments created before 3d have neither (migration `AddCarrierDetails`, created with `dotnet ef migrations add AddCarrierDetails --project src/Shipping.Infrastructure --startup-project src/Shipping.Api`). `Shipment.RecordCarrierDetails(...)` returns false, and nothing is written, when the details are unchanged. Different details replace the old ones (PUT semantics): that only happens if the carrier booked the shipment again, for example because FakeShippingCarrier lost its in-memory idempotency on a restart.

- New internal endpoint **`PUT /v1/shipments/{id}/carrier-details`** with body `RecordCarrierDetailsRequest(TrackingNumber, EstimatedDeliveryDate)`, which requires `InternalService` (`X-Internal-Api-Key`). Responses: `200` `ShipmentResponse`, `400` validation (FluentValidation: tracking number required, ≤ 64; date required), `401` without the key, `404` unknown shipment, `409` on `DbUpdateConcurrencyException` (now mapped in Shipping.Api's exception handler; it used to have no update path at all).
- `ShipmentResponse` gains optional trailing `TrackingNumber` and `EstimatedDeliveryDate` (additive), so the open `GET /v1/shipments/{orderId}` returns them.
- Tests: recorded details come back from the GET; the same PUT twice is a no-op that leaves `RowVersion` unchanged and keeps one shipment; `401` without the key, and nothing recorded; `404` for an unknown shipment; `400` for a missing tracking number; two conflicting updates throw `DbUpdateConcurrencyException` and the first writer wins (the same database-level pattern as Orders.Api's `OrderConcurrencyTests`). Domain tests cover `RecordCarrierDetails`.

**Host and endpoint.** `services/workers-shipping` has the same shape as the other two workers: `AddWorkerHost("Workers.Shipping")`, `WorkerReceiveEndpoint<ArrangeShipmentConsumer>` on **`shipping-queue`**, and `ArrangeShipmentConsumerDefinition` applying `UseWorkerPipeline`. Readiness checks Service Bus (`shipping-queue`), the bus, and the `/health` of Shipping.Api, FakeShippingCarrier and Orders.Api. Typed clients are `ShippingApiClient` (`ShippingApi:BaseUrl`), `ShippingCarrierClient` (`ShippingCarrier:BaseUrl`) and `OrdersApiClient`.

**`ArrangeShipmentConsumer`**, in a log scope carrying `OrderId` and `CorrelationId`:

1. `POST /v1/shipments` (`CreateShipmentRequest`, idempotent by OrderId) → `ShipmentResponse`.
2. If that shipment already has a tracking number (a redelivery after step 4 succeeded), reuse it and skip to step 5, so the carrier isn't booked again.
3. Otherwise `POST /v1/carrier/shipments` (`CreateCarrierShipmentRequest(ShipmentId, RecipientName, Address)`) with **`Idempotency-Key` = the ShipmentId from Shipping.Api, not the OrderId**. The ShipmentId is stable across redeliveries (Shipping.Api returns the same one for the same order), so a redelivery reuses the same carrier booking and gets the same tracking number back.
4. `PUT /v1/shipments/{id}/carrier-details` with the tracking number and estimated delivery date.
5. `PUT …/status Shipped`. **It stops at `Shipped`**: `Completed` is the Milestone 4 saga's final step (there's a comment saying so). A `422` is acknowledged as `StepAlreadyDone`.

It sends nothing, so the outbox has nothing to hold back here. Same redelivery, resilience and logging rules as the other workers (there's no payment data in this step).

**Compose.** `workers-shipping` (port 5109 → 8080) depends on `shipping-api`, `fake-shipping-carrier` and `orders-api` being *healthy* and `servicebus-emulator` being *started*. Its healthcheck is `/health/ready`.

**Tests** (`Workers.Shipping.Tests`): the happy path checks every call's path, body and API key, the carrier's `Idempotency-Key` = ShipmentId (and ≠ OrderId), the recorded tracking number, `Shipped`, and that nothing is sent. The same message twice gives the same carrier `Idempotency-Key` both times and no fault. A redelivery whose shipment already has a tracking number makes no carrier call. A 422 is acknowledged. A carrier 503 twice then 200 is absorbed with the same key on every attempt. A hanging carrier times out per attempt. A persistent Shipping.Api 503 dead-letters once after the retries and redeliveries. A carrier failure that clears after the first redelivery succeeds with the same key throughout. A 404 from carrier-details is neither retried nor redelivered. The log scope carries the OrderId, and the configuration matches `Config.json` and `appsettings.json`.

---

## 12. As-built: Milestone 3e (Event Grid namespace topic, Workers.Notification)

### Parts 1–3, in brief

- **Part 1, carry-overs.** Every worker's downstream `HttpClient` gets a 2 s `ConnectTimeout`, plus a `ConnectCallback` that abandons a pending DNS lookup when it fires. With that, a stopped container fails each attempt in 2 s instead of 4–5 s, and a 45–50 s Inventory.Api outage now goes through delayed redelivery (see the end of section 10). FakePaymentGateway formats amounts as `5000.00 USD`.
- **Part 2, the probe.** Section 2b: what the pinned emulator's namespace-topic API does, pinned by guard tests, and the Microsoft Learn re-check.
- **Part 3, the publisher.** Section 2: Orders.Api publishes the data-minimized `OrderPlacedNotificationV1` CloudEvent to the `order-events` namespace topic with `EventGridSenderClient`.

### Part 4: Workers.Notification

**Host.** `services/workers-notification` has the same shape as the other workers: Web SDK, `/health` and `/health/ready` only, Serilog to console and Seq (`Service = "Workers.Notification"`), and a 30 s `ShutdownTimeout`. It uses `builder.AddWorkerHostCore(...)`, a new variant of the shared `AddWorkerHost` without the Service Bus clients, and `MapWorkerHealthEndpoints()`. It uses **no MassTransit and no Service Bus**. It references only `BuildingBlocks.Messaging` (the host shape) and `Integration.EventBus` (the notification contract), not `Orders.Contracts`. MassTransit's core assembly still arrives transitively through both; nothing here calls it. Compose: `workers-notification`, port 5110 → 8080, depends on `eventgridemulator` (started) and `seq`, healthcheck `/health/ready`.

**Configuration.** `EventGrid:Endpoint`/`TopicName`/`SubscriptionName`/`AccessKey` say where to pull. `Notifications:*` sets how, every value explicit in `appsettings.json`: `MaxEvents` 10, `MaxWaitTime` 10 s, `NetworkTimeout` 65 s, `ClientMaxRetries` 3, `MaxDeliveryAttempts` 5, `ReleaseDelaySeconds` 10, `PauseAfterRelease` 5 s, receive backoff from 1 s to 30 s, `RecentlyHandledCapacity` 10 000 and `SettleTimeout` 5 s. The `EventGridReceiverClient` gets explicit SDK options: exponential retry, 3 retries from 500 ms up to 5 s, and the 65 s network timeout. The network timeout has to exceed both Azure's `maxWaitTime` and the emulator's fixed 50 s hold (section 2b), and options validation enforces that it exceeds `MaxWaitTime`.

**The pull loop** (`NotificationPullLoop`, a `BackgroundService`) talks to Event Grid through a thin seam, `INotificationEventSource`, with operations receive, acknowledge, release and reject. `EventGridNotificationEventSource` implements it over the GA `EventGridReceiverClient`. A settle call that comes back with failed lock tokens throws, so it gets logged. The loop receives a batch, then for each event, inside a log scope carrying **`CloudEventId`** and **`OrderId`** (the OrderId is parsed from the `orders/{OrderId}` subject, so even an unreadable event has it):

1. **Duplicate** (a CloudEvent id handled before) → acknowledge without notifying (`DuplicateEventSkipped`). Event Grid delivers at least once. `RecentlyHandledEvents` is a bounded in-memory set (10 000 ids, oldest evicted). An id is added *before* the acknowledge, so a lost acknowledge produces a skipped duplicate rather than a second notification. In memory only: a restart or a second instance forgets it. A real email sender would need a durable dedupe store keyed by the event id (a comment says so).
2. **Unknown type, or data that doesn't deserialize** as `OrderPlacedNotificationV1` (or lacks `OrderId`/`CustomerId`) → **Reject** and log the alertable **`NotificationEventRejected`** (EventId 4101, Error). That is the poison path. The emulator has no dead-letter destination, so the log entry is the only trace. **In Azure the subscription would dead-letter rejected events to a storage blob container** configured on it, where they can be inspected and replayed.
3. **Too many deliveries** → Reject + `NotificationEventRejected`. The count is the larger of the broker's `deliveryCount` (what Azure provides) and the worker's own count per CloudEvent id (`DeliveryAttempts`, bounded the same way). The worker needs its own count because the emulator reports 1 on every redelivery, so without it a persistent failure would be released forever. A mutation check (using the broker count alone) makes the test for this time out.
4. **Handle** → "send" the notification, then **Acknowledge**. Template **`order-received`**, or **`order-under-review`** when `RequiresReview` is set. `LoggingCustomerNotifier` sends **no email**: this sample has no mail provider, so "sending" is the structured **`CustomerNotified`** log entry (EventId 4100: CustomerId, OrderId, template, total, line count). A comment says so.
5. **Transient failure** (any exception from the notifier) → **Release** with a 10 s delay, and log `NotificationDeferred`. Azure honors the delay; the emulator hands the event straight back, so the loop also pauses for `PauseAfterRelease` after any release, instead of spinning.

**Resilience.** A failed receive backs off 1 s, 2 s, 4 s, … capped at 30 s (`ReceiveFailed`), and a successful receive resets the backoff. Together with the SDK's own retries, an unreachable emulator costs one attempt every 15–45 s, never a hot loop (verified live, section 10). A failed settle is logged (`SettleFailed`): in Azure the event comes back when its lock expires, and the dedupe set or the delivery limit deals with it.

**Graceful shutdown.** The loop honors the stopping token. A receive that is waiting gets cancelled. Every event that was received but not handled is **released** (`ReleasedOnShutdown`, bounded by `SettleTimeout`): the rest of the batch, and the event whose notification shutdown interrupted. Settling an event that was handled still happens after the stopping token fires, since a lock left behind is stranded in the emulator. One residual risk: a receive cancelled at shutdown at the exact moment an event arrives can leave that event locked in the emulator until it restarts (section 2b).

**Readiness** (`EventGridSubscriptionHealthCheck`, tag `ready`, 5 s timeout): an **acknowledge of a lock token that can't exist** (`readiness-probe`). It is the cheapest call that touches the endpoint, topic and subscription without receiving, locking or settling anything. The emulator answers 200 with the token listed as failed (pinned by a guard test). A `400` also counts as reachable, because Azure's answer to a malformed token wasn't verified. A receive is unsuitable: it can take an event, and it waits up to 50 s when there is none.

**Tests** (`Workers.Notification.Tests`, 15). Unit tests drive the real loop as a hosted service against a scripted `FakeEventSource`, which puts a released event back the way the emulator does, with `deliveryCount` either constant (emulator) or counting (Azure). They cover: valid event → `CustomerNotified` (`order-received`) then acknowledge; flagged order → `order-under-review`; four kinds of malformed event (unknown type, invalid JSON, missing fields, `null`) → reject + alert, never acknowledged or notified, with the scope still carrying the CloudEvent id and OrderId; a transient failure → release, pause, then success on redelivery; a persistent failure with the emulator's constant count → rejected after `MaxDeliveryAttempts`; a broker count over the maximum → rejected without another attempt; a duplicate id → notified once, both deliveries acknowledged; shutdown mid-notification → that event and the rest of its batch released; shutdown during an empty receive → stops promptly; receive failures → 1/2/4/8/8/8 s (capped), then 1 s again after a success; and every log line for an event carries its CloudEvent id and OrderId. The integration test runs the real host (`WebApplicationFactory<Program>`) against the pinned emulator container: readiness is `200`, an event sent to `order-events` is received and handled (notifier swapped for a recording one), and after the host stops, a further receive comes back empty, so the worker had acknowledged it.

### Deferred to Milestone 4, and where each item stands

Milestone 3 is complete. These were the known, documented gaps it left to the Milestone 4 saga (Durable Functions, `services/order-fulfillment-orchestrator`), updated as of Milestone 4:

- **Stranded reservations on decline. Closed.** A decline now releases the reservation (keyed by OrderId, `ReleaseInventory`) and ends the order `Compensated`; a shipping failure refunds and releases. The `TODO(Milestone 4)` in `ChargePaymentConsumer` is gone. The automated test `docs/coding-standards.md` requires is `FulfillmentSagaEndToEndTests.DeclinedPayment_ReleasesTheReservation_RestoresStock_AndEndsCompensated` (category `E2E`, against compose), on top of the orchestrator's unit tests for every compensation path (section 13).
- **`Completed` status. Closed.** The saga's last step sets `Completed` right after `Shipped` (a real system would wait for a delivery confirmation; a comment says so).
- **Releasing `PendingReview` orders. Closed.** `POST /v1/internal/orders/{id}/approve` and `/reject` (section 13); the `TODO` in `CreateOrderCommandHandler` is gone.
- **The saga takes over `order-placed-trigger` and the worker chain. Closed.** The orchestrator's `StartFulfillment` consumes `order-placed-trigger`; `inventory-queue` carries `ReserveInventory`/`ReleaseInventory`; the workers reply on `fulfillment-replies` and no longer send each other commands or call Orders.Api.
- **Open, from Milestone 5 (section 15):**
  1. **Any partner token can read any order.** `GET /v1/orders/{id}` and `GET /v1/orders?customerId=` check only the `partner.orders` scope, not which customers a client may see. The Storefront closes it for its own users (it answers `404` for an order whose `CustomerId` isn't the signed-in user's), but a partner can still read every order by id or customer. The fix is per-client data scoping in Orders.Api (a client-to-customers mapping, or customer identity carried in the token).
  2. **Orders.Api trusts the `UnitPrice` the caller sends.** The Storefront never takes a price from the browser or the session (it re-reads each product from Inventory.Api at checkout), but a partner could post any price. The fix is re-pricing in Orders.Api from Inventory.Api (or a price snapshot it owns) before the order is accepted.
  3. **`POST /v1/orders` has no idempotency key.** A client that times out can't tell whether the order was created. The Storefront therefore never retries it (its client retries only safe methods), so a timeout surfaces as an error the customer may retry by hand, possibly placing the order twice. The fix is an `Idempotency-Key` header, as on the Enterprise Systems endpoints.
- **Still open, carried from Milestone 3:** republishing notifications lost to an Event Grid emulator restart (section 10) is not automated, and Workers.Notification's dedupe set is in memory only (a durable store comes with a real email sender).
- **The four open risks Milestone 4 left, and where they stand after Milestone 4b** (sections 13 and 14 have the detail):
  1. **A late forward command acting on a compensated order. Closed.** Every compensation now leaves a tombstone (a `Cancelled` reservation, a `Voided` charge, a cancelled shipment and carrier booking), and a later create for the order returns it instead of acting; creates and compensations racing for the same order resolve to one winner through a unique key. Evidence: the tombstone tests in every service (both orderings and a concurrent run), and `StaleCommandEndToEndTests`, which holds back a real `ChargePayment` and a real `ReserveInventory`, lets the saga compensate, resubmits them as the DLQ runbook does, and finds nothing charged and no stock held. A forward command also expires with its step's reply timeout (dead-lettered on expiry) as a second guard.
  2. **The payment token in the task hub's history. Closed for new instances.** The token stays in OrdersDb and the gateway; Workers.Payment fetches it just in time. Evidence: the orchestrator test that serializes every stored input and output, and a live instance's full history with the token 0 times. History recorded before Milestone 4b still holds it until the purge (7 days by default) or `down -v` removes it; the shipping name and address remain in history, bounded by the purge.
  3. **Compensation not cancelling the shipment. Closed.** `CancelShipment` cancels at Shipping.Api and the carrier (or leaves tombstones there) after a shipping failure or timeout. Evidence: the cancellation tests, and the live shipping-failure run in section 10 (shipment `Cancelled`, carrier booking cancelled).
  4. **A status update that fails after its retries. Documented and alerted, not automated.** The orchestration still fails and leaves the order in its last status, but now logs the alertable `OrderStatusUpdateFailed` (4209, OrderId and target status) first, and the runbook in section 10 has the recovery steps.


---

## 13. As-built: Milestone 4 (Order Fulfillment saga)

### Part 1: the probe

Section 2c: Azure Functions isolated on .NET 10 with Durable Functions on Azurite, Service Bus triggers against the pinned emulator, and the `MassTransitEnvelope` helper the orchestrator uses to speak MassTransit's wire format. All of it was probed against the compose stack and is pinned by guard tests.

### Part 2: commands, replies, and the workers as task executors

**The shape.** The saga sends one command per step to a worker queue; the worker does the work and sends **one reply** to `fulfillment-replies`. Workers no longer call Orders.Api and no longer send each other the next command: the saga owns the order's status and the sequence. The Milestone 3 chain (Inventory → `payment-queue` → `shipping-queue`, each worker updating the status) is gone.

**Contracts** (`Integration.EventBus`, additive-only like everything there):

| Queue | Command (`Commands/`) | Worker | Replies (`Replies/`) |
|---|---|---|---|
| `inventory-queue` | `ReserveInventory(CommandId, OrderId, Lines)` | Workers.Inventory | `InventoryReserved(…, ReservationId)` / `InventoryReservationFailed(…, Reason)` |
| `inventory-queue` | `ReleaseInventory(CommandId, OrderId)` | Workers.Inventory | `InventoryReleased(…, ReservationId?, StockReturned)` |
| `payment-queue` | `ChargePayment` (unchanged) | Workers.Payment | `PaymentCharged(…, ChargeId)` / `PaymentDeclined(…, Reason)` |
| `payment-queue` | `RefundPayment(CommandId, OrderId)` | Workers.Payment | `PaymentRefunded(…, RefundedChargeIds)` |
| `shipping-queue` | `ArrangeShipment` (unchanged) | Workers.Shipping | `ShipmentArranged(…, ShipmentId, TrackingNumber, EstimatedDeliveryDate)` / `ShipmentFailed(…, Reason)` |

- Every reply implements `IFulfillmentReply` and carries `OrderId` and the `CommandId` it answers. Workers send it with `ConsumeContext.SendFulfillmentReply(...)` (send, never publish; `CorrelationId` = OrderId), through the endpoint's in-memory outbox, so a reply leaves only if the consumer completes.
- `CommandIds.For<TCommand>(orderId)` derives every CommandId (MD5 of `"<Type>:<OrderId:N>"`, the scheme Milestone 3 used, so the ids of `ChargePayment` and `ArrangeShipment` are unchanged; a test pins that).
- A compensation shares its step's queue (`ReleaseInventory` on `inventory-queue`, `RefundPayment` on `payment-queue`), so a release sent after a reserve is normally handled after it. The exception is a reserve that went through delayed redelivery, covered in part 3.
- `ChargePayment` still carries `RecipientName`/`ShippingAddress`. The payment worker no longer needs them, but fields are never removed.

**Business failure is a reply; only technical failure is an exception.** Insufficient stock, a declined charge and a carrier rejection each become a failure reply that the saga acts on. Only technical failures (an API down, a timeout, a 5xx) go through the in-process retries, delayed redelivery and the dead-letter queue, unchanged from Milestone 3.

**Compensation is keyed by OrderId and never "re-creates to discover".**

- **Inventory.Api `GET /v1/reservations?orderId=`** (`InternalService`): the order's reservation in whatever status, `404` if it never had one, `400` without `orderId`. Read-only, so looking up an order that never reserved creates nothing (tested). `ReleaseInventoryConsumer` looks the reservation up, releases it only if it still holds stock (`POST /v1/reservations/{id}/release`, already idempotent), and replies `InventoryReleased`. No reservation, an already released one, or one that was short of stock is a successful no-op reply. Re-POSTing `/v1/reservations` to learn the id would *reserve* stock for an order that never had any, so it is never done.
- **FakePaymentGateway `GET /v1/charges?orderId=`** (`InternalService`): every charge recorded for the order with its current status, or an empty list if it was never charged. `RefundPaymentConsumer` refunds each `Approved` charge with `Idempotency-Key` = `refund:<ChargeId>` (so the same charge is never refunded twice), counts `Refunded` ones as done, skips `Declined`, and replies `PaymentRefunded` with the refunded charge ids (empty when nothing was charged).
- A reserve that arrives after its order was released gets the replayed `Released` reservation from Inventory.Api, which `ReserveInventoryConsumer` answers with `InventoryReservationFailed` rather than holding stock again.

**Workers** (all three keep the shared plumbing in `BuildingBlocks.Messaging/Workers`, with unchanged behavior):

- **Workers.Inventory**: the temporary `order-placed-trigger` consumer (`OrderPlacedConsumer`) and its `OrdersApiClient` are gone. `ReserveInventoryConsumer` and `ReleaseInventoryConsumer` share one endpoint on `inventory-queue` (`Worker:InventoryQueue`). Readiness probes `inventory-queue` and Inventory.Api. Its tests moved onto the shared `WorkerTestSupport.cs`, like the other workers.
- **Workers.Payment**: `ChargePaymentConsumer` replies instead of updating the status and sending `ArrangeShipment`. `RefundPaymentConsumer` joins it on `payment-queue`. No Orders.Api client.
- **Workers.Shipping**: creates the shipment, books the carrier, records the tracking number, and replies `ShipmentArranged`. It no longer marks the order `Shipped`. A carrier `422` becomes a `ShipmentFailed` reply carrying the carrier's problem detail; the Shipping.Api shipment stays, without carrier details. No Orders.Api client.
- Compose: the workers no longer depend on `orders-api` or get `OrdersApi__BaseUrl`.

**Two consumers on one endpoint.** `WorkerReceiveEndpoint<TConsumer1, TConsumer2>` hosts both consumers of a queue. Each consumer definition still applies `UseWorkerPipeline`, which now adds the `DeadLetterAlertFilter` only **once per endpoint** (tracked per endpoint configurator), with each consumer contributing how to find the OrderId in its message type. Without that, a dead-lettered message logs `MessageDeadLettered` twice (checked by mutation: the payment worker's persistent-failure test then sees two alerts).

**FakeShippingCarrier fault injection.** `ShippingCarrier:RejectAllShipments` (default `false`) makes every booking a `422` problem ("Shipment rejected by the carrier."). Compose sets it from `SHIPPING_CARRIER_REJECT_ALL` (optional in `infra/.env`, default `false`) for the shipping-failure check in section 10. A rejection isn't remembered under its `Idempotency-Key`, so turning the switch off lets a retry book normally.

**Tests.** Integration.EventBus: deterministic CommandIds (including the Milestone 3 scheme), queue names, and the JSON shape of every reply. Inventory.Api: the lookup in every status, 404 without creating anything, 400, 401. FakePaymentGateway: the lookup before and after a refund, an empty list for an uncharged order, 400, 401. FakeShippingCarrier: accepted by default, 422 with the switch. Workers (harness, as before): each reply's destination, CorrelationId, CommandId and content; no status call and no other message; failure outcomes as replies with no fault; redelivered commands reply identically; release and refund as by-order lookups that never POST a reservation or charge, and no-ops when there is nothing to undo. The redelivery, retry, resilience, dead-letter (exactly once with two consumers per endpoint), outbox, log-scope and token-hygiene tests are kept, reshaped for replies.

### Part 3: the orchestrator

`services/order-fulfillment-orchestrator` (Azure Functions isolated worker, .NET 10, Durable Functions on Azurite; section 2c). The part 1 probe functions are gone.

**Start: `StartFulfillment`**, Service Bus-triggered on `order-placed-trigger`, which nothing else consumes any more. It reads `OrderPlaced` from MassTransit's envelope and schedules `OrderFulfillmentOrchestrator` with **instance id = OrderId**, so there is at most one saga per order. The decisions live in `FulfillmentStarter` (unit-tested through the `IOrchestrationGateway` seam):

- **Duplicate delivery never starts a second instance.** The existing instance's status is checked first. That check matters most for a *finished* instance: scheduling an existing id replaces it when it is in a non-running state (the extension's default `overridableExistingInstanceStates`), so without the check a redelivered `OrderPlaced` would rerun a completed saga. Two deliveries racing past the check: the second schedule fails while the first instance is pending or running, a re-check finds the instance, and it is logged as `DuplicateStartIgnored` (4202). Any other schedule failure is rethrown, so Service Bus redelivers the message.
- `RequiresReview = true` is ignored (`FlaggedOrderIgnored`, 4203), defensively: the router already sends flagged orders nowhere.
- `OrderCancelled` (which the router also sends to `order-placed-trigger`; nothing raises it yet) is logged and completed. Anything else on the queue throws, so it ends up in the dead-letter queue after 5 deliveries.
- The input (`FulfillmentInput`) carries everything the commands need, including the payment token, plus the reply timeouts (`SagaTimeouts`). The orchestrator never reads configuration. The token is therefore in the task hub's history (Azurite, or the storage account in Azure), the same exposure the MassTransit outbox rows have. `traceInputsAndOutputs` stays off, so the host logs inputs only as `(Redacted N characters)`, `FulfillmentInput.ToString()` masks the token, and reading history needs the system key.

**Replies: `RelayFulfillmentReply`**, Service Bus-triggered on `fulfillment-replies`. `ReplyRelay` maps each reply to one event per step (`InventoryResult`, `PaymentResult`, `ShipmentResult`, `ReleaseResult`, `RefundResult`; `SagaEvents.ToEvent`) and raises it on the instance named by the reply's `OrderId` (not the native `CorrelationId`, which MassTransit 8 leaves empty). A reply for a missing or finished instance (`Completed`, `Failed`, `Terminated`) is logged as `ReplyDropped` (4204) and completed. A reply for a running instance that isn't waiting for it is buffered by Durable Functions and never read. A message that isn't a reply throws (and is dead-lettered after 5 deliveries).

**The orchestrator: `OrderFulfillmentSaga`.** Deterministic: no I/O outside activities, timeouts from the input, Durable timers based on `context.CurrentUtcDateTime`, logging only through the replay-safe logger. Each step is an activity that sends one command (deterministic `CommandId`, `CorrelationId` = OrderId), then `WaitForExternalEvent` with the step timeout:

| Step | Success | Business failure | Reply timeout, or the command couldn't be sent |
|---|---|---|---|
| 1. `ReserveInventory` | status `InventoryReserved` | status `Failed` (the reason from Inventory.Api) | `ReleaseInventory`, then `Failed` (`Pending` can't go to `Compensated`) |
| 2. `ChargePayment` | status `PaymentCharged` | decline → `ReleaseInventory` → `Compensated` | `RefundPayment` **and** `ReleaseInventory` → `Compensated` |
| 3. `ArrangeShipment` | status `Shipped` (reason: the tracking number) | `RefundPayment` and `ReleaseInventory` → `Compensated` | the same |
| 4. Complete | status `Completed` | | |

- *Step 4:* a real system would complete on a delivery confirmation from the carrier (another external event with a much longer timeout); here `Completed` immediately follows `Shipped`, and a comment says so.
- *Timeouts:* on a payment timeout the saga refunds as well as releases, because the charge may still land after the saga gave up. A refund of something never charged is a no-op. Step 1's timeout releases for the same reason.
- *Compensation:* both commands are sent, then both replies are awaited together with the compensation timeout. If a compensation can't be sent or doesn't answer in time, the order ends **`Failed`** and the saga logs the alertable **`CompensationFailed`** (4201, Error) naming what didn't complete. It never retries a compensation in a loop.
- **A late reply after a timeout is safe** (a comment in the orchestrator says so): every compensation is keyed by OrderId and idempotent, and a no-op when there is nothing to undo, so the saga can always send it without knowing whether the step happened. Compensations share their step's queue, so a release sent after a reserve is handled after it.
- *Closed in Milestone 4b (section 14): every compensation now leaves a tombstone, so the race below can no longer reserve, charge or ship anything. Kept as the Milestone 4 record.* **Residual race, stated plainly:** if a forward command is still being retried by its worker when the saga gives up (delayed redelivery re-sends it as a scheduled message, which can land *behind* the compensation on the same queue), the late step can happen after its compensation: stock reserved or a card charged for a compensated order. The default timeouts (`Fulfillment:StepTimeout` and `Fulfillment:CompensationTimeout`, 10 minutes each) are deliberately longer than a worker's whole retry window (in-process retries plus 30 s, 2 min and 5 min of delayed redelivery, about 8 minutes), so by the time a step times out its command has been handled or dead-lettered. A late reserve of an already *released* reservation is refused by Inventory.Api's replay (`InventoryReservationFailed`). The remaining hole is a dead-lettered forward command that someone resubmits after the saga finished; the DLQ runbook (section 10) now says not to.
- *Status updates* are the `UpdateOrderStatus` activity (`PUT /v1/internal/orders/{id}/status` with the internal key, through the same `AddDownstreamApiClient` pipeline as the workers). A `422` is logged as `StatusUpdateRejected` (4206) and the saga carries on: the saga is the only writer, so a 422 means someone changed the order by hand.
- *Activity retries:* every activity runs with a Durable retry policy (5 attempts, 2 s doubling to 1 min) on top of its client's own retries. A send that still fails is logged as `CommandNotSent` (4208) and handled like a reply timeout. A status update that still fails fails the orchestration (the instance shows `Failed` with the error in the status endpoint), leaving the order in its last status; that case is not automated.
- The instance's custom status shows the step in progress (`ReservingInventory`, `ChargingPayment`, `ArrangingShipment`, `Compensating`, then the final status), and its output is a `FulfillmentOutcome` (status, reason, tracking number, whether compensation failed).

**Releasing reviewed orders (deferred from Milestone 3).** Orders.Api has two new key-protected endpoints in the `/v1/internal` group (`ReviewOrderCommand`, MediatR):

- **`POST /v1/internal/orders/{id}/approve`**: `PendingReview` → `Pending`, then `OrderPlaced` with `RequiresReview = false` through both outboxes in the same `SaveChangesAsync`. The Service Bus leg routes it to `order-placed-trigger`, which starts the saga; the Event Grid leg notifies the customer that the order was received (it was announced "under review" at creation). Approving an order that is already `Pending` is a no-op that publishes nothing.
- **`POST /v1/internal/orders/{id}/reject`**: `PendingReview` → `Failed`; rejecting an already `Failed` order is a no-op.
- Both take an optional `ReviewDecisionRequest(Reason)` (≤ 500 characters, logged as `OrderReviewed`, 3002). Any other status is a `422` (an order that never needed review, or one already being fulfilled), an unknown order `404`, a missing key `401`, and two reviewers racing `409` (the second save's outbox rows roll back with it).
- Tests: approve moves the order to `Pending` and an `OrderPlaced` with `requiresReview: false` (and the token) reaches `order-placed-trigger`; approve twice writes one MassTransit outbox row and reject none (asserted inside a rolled-back transaction, as in the fraud-check tests); reject moves to `Failed`; 422 for four other statuses; 404; 401; 400 for an overlong reason.

**Hosting.** `Dockerfile` (repo-root build context, the pinned Functions image) and the compose service `order-fulfillment-orchestrator` (port `5111` → 80) from part 1, now also depending on `orders-api` being healthy, with `OrdersApi__BaseUrl`, `InternalAuth__ApiKey` and the optional `FULFILLMENT_STEP_TIMEOUT`/`FULFILLMENT_COMPENSATION_TIMEOUT` (default `00:10:00`). Settings are in the orchestrator's own `appsettings.json` (resilience, timeouts), loaded explicitly from the app folder because the Functions host's working directory isn't it. Readiness (`/health/ready`) checks `fulfillment-replies` and Orders.Api's `/health`.

**Inspecting an instance.** The instance id is the OrderId. With the system key (section 2c shows how to read it from the container):

```bash
curl -s "http://localhost:5111/runtime/webhooks/durabletask/instances/<orderId>?showHistory=true&showHistoryOutput=true&code=$key"
```

returns `runtimeStatus`, `customStatus` (the step), `output` (the `FulfillmentOutcome`) and `historyEvents`: `ExecutionStarted`, then per step `TaskCompleted` (the send activity), `TimerCreated` (the timeout), `EventRaised` (the reply) and `TaskCompleted` (`UpdateOrderStatus`), ending with `ExecutionCompleted`. Without the key the endpoint answers `401`. In Seq, `OrderId = '<id>'` shows the saga's lines (`Service = OrderFulfillment.Orchestrator`: `SagaStarted`, the sends, `SagaFinished`) next to the workers'.

**Tests** (`OrderFulfillment.Tests`, unit, no containers): the orchestrator against `FakeOrchestrationContext`, a `TaskOrchestrationContext` whose activities are recorded and whose external events are scripted or time out. The SDK's own `WaitForExternalEvent(name, timeout)` runs unmodified on top of it, racing the fake's event against its timer. Covered: the happy path's exact sequence of activities, waits and statuses; the input's timeouts on every wait; insufficient stock → `Failed` with no compensation; decline → release → `Compensated`; shipment failure → refund + release → `Compensated`; a timeout at each step with its compensation; a compensation that times out, and one that can't be sent → `Failed` + `CompensationFailed`; a forward command that can't be sent → compensated like a timeout; missing details → `Failed` with nothing sent; a rejected status update → logged, saga carries on; the custom status; every log line scoped with the OrderId and free of the token. `FulfillmentStarter` and `ReplyRelay` against a fake gateway, with real envelopes: scheduled with OrderId as instance id and the configured timeouts; a duplicate ignored whatever the first instance's status (running, pending, completed, failed); the scheduling race; other schedule failures rethrown; a flagged order never scheduled; `OrderCancelled` ignored and anything else rejected; every reply raised as its step's event; replies for missing or finished instances dropped; a non-reply rejected. Writing those caught a real bug: the envelope helper used the static type, so a message passed as an interface was written with the interface's URN; it now uses the runtime type.

**End-to-end, by hand against compose** (2026-10-03, after rebuilding the changed services): a normal order went `Pending` → `InventoryReserved` → `PaymentCharged` → **`Completed`** in about 4 s with a tracking number in Shipping.Api; a returning customer's 19 × 275.00 = 5225.00 was reserved, declined, released (stock 68 → 68) and ended **`Compensated`** within a second; with the carrier switch on, an order was charged, rejected by the carrier, refunded (charge status `Refunded`) and released, ending **`Compensated`**; a flagged first order (6 × 275.00) stayed `PendingReview` until `approve`, then went to **`Completed`**; and an instance whose orchestrator was killed while it waited for its payment reply resumed from its history after a restart.

### Part 4: saga tests and docs

- **End-to-end tests against compose** (`OrderFulfillment.Tests/EndToEnd`, `[Trait("Category", "E2E")]` with an `[E2EFact]` that skips unless `MESHLOOM_E2E=1`): a returning customer's order over 5000 ends `Compensated`, its reservation is `Released`, and the product's stock is back at its prior level; a normal order ends `Completed` with a tracking number in Shipping.Api and its stock reduced. `build-all.sh` runs every solution's tests with `--filter "Category!=E2E"`, then, only when `MESHLOOM_E2E=1`, this category in a pass of its own. The tests use the published compose ports (overridable with `MESHLOOM_E2E_ORDERS_URL`, `_INVENTORY_URL`, `_SHIPPING_URL`) and read the internal key from `MESHLOOM_E2E_INTERNAL_API_KEY` or the gitignored `infra/.env`. They assume a quiet stack: another client ordering the same product at the same moment would upset the stock assertion. *(Since Milestone 5 part 0 they assert on their own order's effects instead, and a cross-process lock keeps E2E runs apart: section 15.)*
- **Orchestrator unit tests** (part 3, run in every build) cover the happy path's order of activities and statuses, decline → release → `Compensated`, shipment failure → refund + release → `Compensated`, a reply timeout at each step with its compensation, compensation failure → `Failed` + `CompensationFailed`, a duplicate start ignored, and a flagged order never scheduled.
- **Docs:** section 1 and the new section 1a describe the Processing layer and the workflow as orchestration over messaging, with the Milestone 3 chain for comparison; section 10 has the Milestone 4 end-to-end check and the runbook notes; section 12 closes the Milestone 3 deferrals or says what's still open; sections 10 and 11 say where they're superseded.

---

## 14. As-built: Milestone 4b (hardening the saga)

Milestone 4 left four open risks (section 12). Milestone 4b closes the first three in code and alerts on the fourth.

### Part 1: compensation tombstones, command time-to-live

**The problem.** Retrying a step that already happened was safe, because every create is keyed by OrderId and returns the existing (already released or refunded) record. But a forward command that had **not** run yet when the saga compensated (stuck in delayed redelivery, or dead-lettered and resubmitted later) still acted afterwards: it reserved stock, charged a card, or created and booked a shipment for an order that was already `Compensated`.

**The fix: every compensation leaves a tombstone, and a later create is refused.**

| Service | Compensation (key-protected, idempotent, keyed by OrderId) | When nothing exists yet | A later create for the order |
|---|---|---|---|
| Inventory.Api | `POST /v1/reservations/by-order/{orderId}/release` | records a reservation with the terminal status `Cancelled`, no lines, no stock change | `POST /v1/reservations` answers `422` with the record and the new additive outcome `AlreadyCancelled` (also for a `Released` reservation); nothing is reserved |
| FakePaymentGateway | `POST /v1/charges/by-order/{orderId}/refund` (`Idempotency-Key` required) → `OrderRefundResult(OrderId, Voided, RefundedChargeIds)` | records a charge with the new additive status `Voided`, amount 0 | `POST /v1/charges` (any key) answers with the `Voided` record; a charge that has since been refunded replays as `Refunded` |
| Shipping.Api | `POST /v1/shipments/by-order/{orderId}/cancel` → `CancelShipmentResponse(Shipment, ShipmentExisted)` | records a shipment with status `Cancelled` and `IsTombstone = true` (migration `AddShipmentCancellation` adds `CancelledAt` and `IsTombstone`) | `POST /v1/shipments` returns the cancelled record |
| FakeShippingCarrier | `POST /v1/carrier/shipments/{shipmentId}/cancel` | records a `Cancelled` booking with no tracking number | `POST /v1/carrier/shipments` returns the cancelled booking (`CarrierShipmentResult.Status`, additive) |

- **Races resolve to one winner.** In Inventory.Api and Shipping.Api the unique index on `OrderId` decides: the loser catches the violation and re-reads. If the tombstone loses, the compensation releases or cancels the record that won; if the create loses, it replays the tombstone. The two fakes are in memory, so a per-order record (one entry per OrderId or ShipmentId) plays the unique index, with a lock making each side's multi-dictionary update atomic, the way one database transaction would. Tests cover each ordering and a concurrent run against each service (20 orders racing create and compensate against SQL Server; 50 against each fake): every order ends with nothing reserved, charged or shipped.
- **CancelShipment, a new compensation** (closes risk 3, "compensation doesn't cancel anything at the carrier or in Shipping.Api"). The saga sends it (to `shipping-queue`, with `RefundPayment` and `ReleaseInventory`) after a shipping failure or timeout; `ShipmentCancelled(OrderId, CommandId, ShipmentId?, CarrierCancelled)` answers it as the `CancelResult` event. Workers.Shipping's `CancelShipmentConsumer` cancels at Shipping.Api and, when a real shipment existed, at the carrier too; the carrier cancel also tombstones a booking still in flight.
- **Workers map a tombstone to a failure reply with reason `AlreadyCompensated`** (`FulfillmentReplies.AlreadyCompensated`): `InventoryReservationFailed`, `PaymentDeclined` or `ShipmentFailed`. Workers.Shipping also stops (no carrier booking, no carrier details) when Shipping.Api returns a cancelled shipment or the carrier a cancelled booking. The relay still drops replies for finished instances, which by then these always are.
- The compensating workers now make one call each (`ReleaseByOrderAsync`, `RefundByOrderAsync`, `CancelByOrderAsync`) instead of looking the record up first.

**Time-to-live as a second guard.** Forward commands (`ReserveInventory`, `ChargePayment`, `ArrangeShipment`) carry a message `TimeToLive` equal to their step's reply timeout, the one shared value: `Fulfillment:StepTimeout`, now with optional per-step overrides (`InventoryTimeout`, `PaymentTimeout`, `ShipmentTimeout`; compose: `FULFILLMENT_INVENTORY_TIMEOUT` and so on, defaulting to the step timeout). The envelope carries the matching `expirationTime`, so MassTransit's delayed-redelivery copies keep the expiry (section 2a), and the command queues dead-letter expired messages. Compensations never expire. The tombstone is the actual guarantee; the TTL only stops obviously stale work from being attempted at all.

**Tests.** Inventory.Api, Shipping.Api, FakePaymentGateway and FakeShippingCarrier: tombstone first then create (refused), create first then compensate (undone, then a later create refused), compensation twice (idempotent), the concurrent run, 401 without the key; Shipping.Domain: `Cancel` and `Tombstone`. Workers: release, refund and cancel as single by-order calls; a tombstoned answer replied as `AlreadyCompensated` with no fault (and, for shipping, no carrier booking or details); `CancelShipmentConsumer` with and without an existing shipment. Orchestrator: shipping failure and timeout compensate with `CancelShipment` too, a decline or payment timeout never cancels a shipment, per-step timeouts, and the send activities' TTLs (forward commands expire with their step's timeout, compensations don't). `ServiceBusEmulatorTtlTests` for the probe.

### Part 2: the payment token out of the saga's history, and purging history

**The token lives only in OrdersDb and the gateway now** (closes the open risk in section 12 that the payment token was in the task hub's history).

- **Orders.Api `GET /v1/internal/orders/{id}/payment-method`** (`InternalService`) returns `PaymentMethodResponse(OrderId, PaymentMethodToken)`; `404` for an unknown order or one without a token, `401` without the key (a partner token isn't enough). The handler logs nothing; `PaymentMethodResponse.ToString()` masks the token.
- **Orders.Api stops putting the token in `OrderPlaced`** (on creation and on approval). The field stays, optional and unset, per the additive-only rule. So the token is in no outbox row, no Service Bus message, and no saga input.
- **The saga never carries it.** `FulfillmentInput` has no token field any more (an old `OrderPlaced` that still carries one is ignored), and `ChargePayment.PaymentMethodToken` is optional (additive): the saga sends it unset.
- **Workers.Payment fetches it just in time** (`OrdersApiClient`, the same resilient, key-carrying client as its other dependency), right before charging. A `404` (no payment method on file) is a `PaymentDeclined` reply ("No payment method on file for the order."), not a retry loop. A `ChargePayment` sent before Milestone 4b that still carries a token is charged with it, without a fetch. Workers.Payment depends on `orders-api` again in compose, for this read only; readiness checks it.
- **Tests:** an orchestrator test starts from an `OrderPlaced` that still carries a token and, on the happy path and three compensation paths, serializes the orchestration input, every activity input and output, the custom statuses and the output, and asserts the token (and its unmasked prefix) appears nowhere; the send activity is checked to send `ChargePayment` without a token. Workers.Payment: the fetch (path, key, the fetched token in the gateway request), `404` → decline reply with no charge, a legacy command charged without a fetch, and the existing log-hygiene test now covering the fetched token. Orders.Api: `200` with the key, `401` without it (also with a partner token), `404` unknown, `404` without a token, `ToString()` masked.

**Purging finished history.** `PurgeSagaHistory`, a timer-triggered function (hourly, `0 0 * * * *`), calls `PurgeAllInstancesAsync` for instances that are `Completed`, `Failed` or `Terminated` and were created more than `Fulfillment:HistoryRetention` ago (default 7 days; compose: `FULFILLMENT_HISTORY_RETENTION`). Running, pending and suspended instances are never purged. The lower bound is the Unix epoch, because the Azure Storage backend needs one for its table query. It logs `SagaHistoryPurged` (4210) with the count. `SagaHistoryPurgeTests` cover the filter. Like any non-HTTP function it can be run on demand through the host's admin API (`POST /admin/functions/PurgeSagaHistory` with the master key from `/azure-functions-host/Secrets/host.json`, body `{}`).

- **Existing local history from Milestone 4 still holds tokens**: instances started before this change have the token in their input and in their `SendChargePayment` activity input. The purge removes them once they are older than the retention; to remove them now, run the purge with a short retention, or reset the task hub with `docker compose -f infra/docker-compose.yml down -v` (which resets every local volume).
- **The shipping name and address are still in the history** (in the input and the `ArrangeShipment` activity input): personal data, but less sensitive than a payment reference, and the saga needs them to send `ArrangeShipment` without another lookup. The purge limits how long they stay; a stricter design would fetch them just in time too, the way the token is.

### Part 3: the status-failure alert, the stale-command proof, docs

- **`OrderStatusUpdateFailed`** (4209, Error): when the status-update activity exhausts its retries, the saga logs the OrderId and the target status, then rethrows, so the orchestration fails as before. A unit test checks the alert and that nothing else is sent after it. The recovery steps are step 5 of the DLQ runbook in section 10.
- **The stale-command E2E** (`StaleCommandEndToEndTests`, `MESHLOOM_E2E=1`), the proof that the tombstones hold end to end: a held-back `ChargePayment` resubmitted after the saga compensated finds a `Voided` tombstone and charges nothing, and a held-back `ReserveInventory` finds a `Cancelled` one and holds no stock (section 10 has the run). The tests drive the stack with the docker CLI (`ComposeControl`: stop and start a worker, recreate the orchestrator with `FULFILLMENT_PAYMENT_TIMEOUT` and `FULFILLMENT_INVENTORY_TIMEOUT` overrides, read a worker's log), and every E2E class now shares one xUnit collection, so they never run against the stack at the same time.
- **Docs:** section 12 records how the four Milestone 4 risks stand; section 2a has the time-to-live probe; the DLQ runbook has the tombstone guarantee, the "discard expired forward commands" line and the status-failure recovery.

---

## 15. As-built: Milestone 5 (Storefront)

### Part 0: E2E isolation, test hang timeouts (4b carry-overs)

- **Each E2E test asserts on its own order.** Every test uses a fresh Guid-based CustomerId and checks that order's reservation (outcome and lines), its charges (`GET /v1/charges?orderId=`) and its shipment, never a product's global stock level, which any other order can move. Products are still *picked* by current stock, because an order needs stock to reserve; the class comment says so. Two overlapping runs had broken the 4b stock checks.
- **No concurrent E2E runs, across processes and solutions.** `services/shared-building-blocks/tests/EndToEndSupport.cs` (linked into every E2E suite, like `TestImages.cs`) holds `[E2EFact]` and `E2ELock`: an exclusive `FileStream` (`FileShare.None`) on `<repo>/tmp/e2e.lock`, held for the E2E collection's lifetime by its collection fixture (`E2ELockFixture`). The OS drops it when the process exits or dies, so there are no stale locks. A second run waits up to `MESHLOOM_E2E_LOCK_TIMEOUT` (seconds or `00:10:00`, default 10 minutes), then fails with a message naming the lock file. `E2ELockTests` run the test assembly itself as a second process (`dotnet OrderFulfillment.Tests.dll acquire|hold <path>`): a second acquire times out with that message, and killing the holder frees the lock at once. `tmp/` is gitignored.
- **`build-all.sh` can't hang overnight.** Every `dotnet test` runs with `--blame-hang-timeout` (default `10m`, `MESHLOOM_TEST_HANG_TIMEOUT`) and a mini dump, and each solution's test step runs under coreutils `timeout` (default `20m`, `MESHLOOM_TEST_SOLUTION_TIMEOUT`). A stall fails that solution and the summary prints the dump path. Results go to `TestResults/<solution>/<unit|e2e>/` (gitignored, with `*.dmp` and `*.stackdump`). The script ends with a per-solution PASS/FAIL/SKIP table with test counts and totals, keeps going after a failure, and exits non-zero if any step failed.
- **The stale-command fixture waits for the orchestrator's lease, not just readiness** (the app-lease finding in section 2c), and each stale-command test restarts the worker it stopped in a `finally`, so one failure can't leave the next test without its worker.
- **The gate** (2026-10-04): one uninterrupted `MESHLOOM_E2E=1 ./build-all.sh` against a freshly started stack: 13 solutions' unit tests and the OrderFulfillment E2E suite, **402 passed, 0 failed, 0 skipped**. Two earlier attempts failed and are worth recording: the first was interrupted by the machine entering Modern Standby mid-run (Kernel-Power 506/507), the second exposed the app-lease delay above.

### Part 1: API additions the Storefront needs

The findings from reviewing the code before the milestone were all confirmed; each became a change, an open gap (section 12), or both.

- **Inventory.Api: category filter.** `GET /v1/products?category=` (exact match, case-insensitive whatever the database collation, via `EF.Functions.Collate`) pages within the category, and `GET /v1/products/categories` returns the distinct categories, sorted. Both additive and open, like the other product reads. `ProductCatalogTests` cover the filter, paging inside it, an unknown category and the list.
- **Orders.Api: tracking number and a customer-safe status reason.** `UpdateOrderStatusRequest` gains optional `TrackingNumber` (accepted only with `Shipped`, at most 64 characters) and `StatusReasonCode`; `OrderResponse` gains optional `TrackingNumber` and `StatusReason` (all additive). `Order` gains nullable `TrackingNumber` and `StatusReasonCode` (migration `AddTrackingNumberAndStatusReason`, which also indexes `(CustomerId, CreatedAt)`). The reason is a **code** from the closed set `Orders.Contracts.OrderStatusReasonCodes` (`InsufficientStock`, `PaymentDeclined`, `ShippingUnavailable`, `TimedOut`, `ProcessingError`, `ReviewRejected`); anything else is a `400`. Orders.Api alone maps a code to customer text (`OrderMapping.StatusReasonTexts`, e.g. "Your payment was declined."), so no internal detail (the gateway's decline text, an exception message) can reach a customer: the free-text `Reason` stays log-only. A real status change replaces the code; a repeated one only fills in a missing code, so a redelivery can't erase it. The saga's `UpdateOrderStatus` activity sends the tracking number with `Shipped` and a code with every `Failed` or `Compensated` ending (`OrderStatusChange` gains both, optional, so older history still deserializes); rejecting a reviewed order records `ReviewRejected`.
- **Orders.Api: `GET /v1/orders?customerId=&skip=&take=`** (`PartnerApi`), one customer's orders newest first (`OrderListResponse`; `take` 1-50, `customerId` required). Cheap with the new index, so the Storefront gets a "my orders" page.
- **The Storefront calls Orders.Api with its own client-credentials client, `storefront-web`.** It is a first-party, server-side client: it holds the token server-side and caches it until shortly before expiry. It does **not** use the internal API key: the Storefront is an Experience-layer app, not a Processing-layer service, and `/v1/internal` must stay worker-only (an internal key in a web-facing process would also unlock status changes and payment tokens). It also gets its own client rather than reusing the partner's, so it can be revoked and attributed separately. In Azure this becomes Entra ID: an app registration for the Storefront with an app role on Orders.Api (or a managed identity requesting a token for it), and no shared secret.
- **No committed partner-auth secrets.** `appsettings.json` held the token signing key and `partner-storefront`'s secret (`local-dev-secret-1`). Both are gone, along with any default: the key and every client secret come from user-secrets (`dotnet run`) or `infra/.env` (compose: `ORDERS_PARTNER_SIGNING_KEY`, `PARTNER_CLIENT_SECRET`, `STOREFRONT_CLIENT_SECRET`), and Orders.Api fails fast at startup, naming the commands, without a key of at least 32 bytes or without clients. JwtBearer is configured from the built container's options, so test overrides reach it; the Orders.Api tests generate their own key and secrets per run, and the E2E tests read `PARTNER_CLIENT_SECRET` from `infra/.env` (`E2ESecrets`). Client secrets are now compared in constant time (SHA-256 hashes, `FixedTimeEquals`). The old values stay in public git history; they only ever guarded local containers and are no longer accepted.
- **Ownership and prices are the Storefront's to enforce, and the Orders.Api side stays open** (section 12): any partner token can read any order (the Storefront answers `404` unless the order's `CustomerId` is the signed-in user's), and Orders.Api trusts the caller's `UnitPrice` (the Storefront re-reads every price from Inventory.Api at checkout).

