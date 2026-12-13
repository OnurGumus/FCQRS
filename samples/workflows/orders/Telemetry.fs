module Telemetry

open System
open Microsoft.AspNetCore.Builder
open Microsoft.Extensions.DependencyInjection
open OpenTelemetry
open OpenTelemetry.Logs
open OpenTelemetry.Metrics
open OpenTelemetry.Resources
open OpenTelemetry.Trace

// Registers traces, metrics, and logs, and exports all three over OTLP.
// The endpoint comes from OTEL_EXPORTER_OTLP_ENDPOINT, which
// Properties/launchSettings.json sets to the Aspire dashboard.
let add (builder: WebApplicationBuilder) =
    builder.Services
        .AddOpenTelemetry()
        // The name the dashboard lists this program under.
        .ConfigureResource(fun resource ->
            resource.AddService "orders" |> ignore)
        .WithTracing(fun tracing ->
            tracing
                // FCQRS's spans: "FCQRS", "FCQRS.Saga", "FCQRS.Query", and
                // "FCQRS.Workflow". A source that is not listed here creates
                // no spans.
                .AddSource(FCQRS.Common.Telemetry.AllActivitySources)
                // One span per HTTP request received, and one per request
                // sent with HttpClient.
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
            |> ignore)
        .WithMetrics(fun metrics ->
            metrics
                // The workflow instruments, such as fcqrs.workflow.started.
                .AddMeter(FCQRS.Workflows.WorkflowTelemetry.MeterName)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
            |> ignore)
        // Every ILogger line, including the ones FCQRS writes. A workflow's
        // lines are in a scope that names the workflow, the instance, and the
        // step. IncludeScopes exports that scope as attributes of the line.
        // IncludeFormattedMessage exports the line's text as well as its
        // template, so the dashboard lists "Workflow order o-1 started".
        .WithLogging(
            (fun _ -> ()),
            (fun options ->
                options.IncludeScopes <- true
                options.IncludeFormattedMessage <- true))
        .UseOtlpExporter()
    |> ignore

// FCQRS ends the process when continuing could corrupt state, and that exit
// skips the normal flush. This hook sends the buffered spans and log lines
// first.
let flushOnFatalExit (services: IServiceProvider) =
    let tracer = services.GetRequiredService<TracerProvider>()
    let logs = services.GetRequiredService<LoggerProvider>()
    FCQRS.Common.Telemetry.FatalFlush <-
        Action(fun () ->
            tracer.ForceFlush 3000 |> ignore
            logs.ForceFlush 3000 |> ignore)
