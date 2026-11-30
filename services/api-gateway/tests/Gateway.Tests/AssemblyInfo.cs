// The instrumented sources (ASP.NET Core, HttpClient) and OpenTelemetry's default propagator are
// process-wide, so a gateway host's tracer provider would see the spans of a test running beside it,
// and a host with AcceptIncomingTraceContext off changes the propagator for the process. One test at
// a time (as in BuildingBlocks.Observability.Tests).
[assembly: CollectionBehavior(DisableTestParallelization = true)]
