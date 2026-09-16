# Sample Application Architecture — Layered API/Event-Driven Reference

This repository models an order-processing system built with a layered architecture: Experience -> Integration -> Processing -> Enterprise Systems, with cross-cutting observability and governance across all layers.

## 1. Layer map

- Experience: Storefront.Web
- Integration: Orders.Api, Service Bus, Event Grid
- Processing: workers and the Durable Functions orchestrator
- Enterprise Systems: Inventory.Api, Shipping.Api, LegacyErp.Adapter, FakePaymentGateway, FakeShippingCarrier
- Observability & Governance: Seq, Aspire Dashboard, health checks, structured logging, policies, and traceable event flow

## 2. Design principles

- One .NET solution per deployable service.
- Domain and contracts are intentionally separated. Domain models stay private to the owning service; contracts are reusable across service boundaries when needed.
- Shared common code lives under the BuildingBlocks solution rather than in a data-owning service.
- Local infrastructure runs in Docker so the services can be developed and tested in isolation without a cloud dependency.

## 3. Local messaging topology

The local infrastructure uses:

- SQL Server for transactional data.
- Service Bus emulator for durable work queues such as payment, inventory, shipping, and the order-placed trigger.
- Event Grid emulator for fan-out notifications and analytics subscribers.
- Seq and the .NET Aspire Dashboard for observability.

This is intentionally local-first and sample-focused: the host services are deliberately lightweight and are meant to evolve into real deployments over time.

## 4. Development notes

The repo is intentionally scaffolded to compile before real business logic is implemented. The goal at Milestone 0 is to establish the repo shape, solution boundaries, build pipeline, and infrastructure definitions so that later milestones can add behavior without reworking the architecture.
