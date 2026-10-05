// The instrumented sources (ASP.NET Core, HttpClient) are process-wide, so every test host's
// tracer provider would see the spans of tests running beside it. One test at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
