---
status: accepted
date: 2026-10-05
---

# 0022. One observability building block: OTLP through a collector locally, Azure Monitor in Azure, Seq as the trace store

## Context and Problem Statement

Nine hosts had copied the same Serilog setup, and traces stopped at the first message hop. The goal was one trace per order across every service, visible to people (a dashboard) and queryable by a test, with the same code locally and in Azure. The Functions host exports to exactly one OTLP endpoint, which it shares with its worker process.

## Considered Options

- Per-service setup; each service exports to the dashboard directly.
- One `AddObservability(serviceName)` call in a shared library; exporters chosen by configuration only; locally a pinned OpenTelemetry Collector fans out.
- For the test's trace store: the Aspire dashboard, a Jaeger container, or Seq.

## Decision Outcome

Chosen option: **one building block, a collector locally, Seq as the trace store.**

- `BuildingBlocks.Observability`: Serilog (console and Seq, `Service`, TraceId/SpanId), OpenTelemetry traces (ASP.NET Core and HttpClient without health endpoints, MassTransit, the Azure SDK senders, EF Core without statement text, `MeshLoom.*`), runtime and business metrics, health checks as metrics, and the hygiene processors (payment tokens and card-like numbers masked everywhere, query-string values dropped, no headers or bodies recorded). All 13 hosts call it, the gateway included.
- Exporters from configuration only: OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, Azure Monitor when `APPLICATIONINSIGHTS_CONNECTION_STRING` is; no endpoint in code. Locally every service, the Functions host too, sends to `otel/opentelemetry-collector`, which forwards everything to the Aspire dashboard and traces to Seq; in Azure, Azure Monitor is the one destination and no collector is needed.
- Seq ingests OTLP traces and returns them by TraceId with SpanId, ParentId and service name, and the same query finds Serilog's log lines: one query, spans and logs. No Jaeger was added. Compose seeds Seq's admin password as a first-run hash so the test can sign in without a password change.
- Sampling is the SDK default (parent-based, always on) locally; in Azure set `OTEL_TRACES_SAMPLER` once at the edge and every service follows its parent.

### Consequences

- Good, because one change reaches every host, and the E2E proves one order is one trace (no orphans) against Seq.
- Bad, because the local stack gained three containers (collector, dashboard, Seq), all pinned.
- Bad, because some redaction relies on reflection into `ActivityEvent` internals; a runtime change would fail `TelemetryHygieneTests` rather than leak.

## More Information

- [architecture.md](../architecture.md) §2d (the probe: the collector, the trace store), §16 parts 2, 4 and 5.
- Commits `b121791` Milestone 6 part 1, `f4b8340` Milestone 6 part 2, `ad0236b` Milestone 6 part 4, `3f10603` Milestone 6 part 5.
