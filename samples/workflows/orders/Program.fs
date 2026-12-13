open System
open System.IO
open System.Net.Http
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open OpenTelemetry.Metrics
open OpenTelemetry.Trace
open FCQRS.Actor
open FCQRS.FSharp
open FCQRS.Workflows
open Order

// FCQRS reserves '~' for topics and '#' for later runs.
let valid (id: string) =
    not (String.IsNullOrWhiteSpace id) && not (id.Contains '~' || id.Contains '#')

let invalid =
    Results.BadRequest {| error = "The ID must be non-blank and contain neither '~' nor '#'." |}

let orderLocation (id: string) =
    "/orders/" + Uri.EscapeDataString id

[<EntryPoint>]
let main args =
    let builder = WebApplication.CreateBuilder(args)
    Telemetry.add builder
    // ASP.NET Core logs every request at Information. Those lines would
    // outnumber the workflow's.
    builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning) |> ignore
    use app = builder.Build()

    // Create the telemetry providers before FCQRS starts. A span that starts
    // while no provider listens is dropped, and registering the workflow can
    // resume instances at once.
    app.Services.GetRequiredService<TracerProvider>() |> ignore
    app.Services.GetRequiredService<MeterProvider>() |> ignore
    Telemetry.flushOnFatalExit app.Services

    // The journal is a SQLite file beside the binary. FCQRS logs through the
    // host's logger factory, so its lines reach the dashboard.
    let database = Path.Combine(AppContext.BaseDirectory, "orders.db")
    let logging = app.Services.GetRequiredService<ILoggerFactory>()
    let connection = Fcqrs.connect DBType.Sqlite $"Data Source={database}"
    use http = new HttpClient()
    let api = Fcqrs.actor builder.Configuration logging (Some connection) "orders"
    try
        // Registering the workflow resumes the instances that were running
        // when the process last stopped. A resumed reserve-stock step calls
        // the warehouse endpoint in this process, so the server must listen
        // first. The registration therefore runs after app.Start() below.
        let orders =
            lazy (
                http.BaseAddress <- Uri(Seq.head app.Urls)
                let warehouse =
                    { new IWarehouse with
                        member _.Reserve(key, item, quantity, cancel) =
                            Warehouse.reserve http key item quantity cancel }
                Workflows.register api (definition warehouse))

        Warehouse.mapEndpoints app

        // Starts an order. The reply is sent once the start is stored. The
        // workflow then runs on its own. A second start with the same ID
        // stores nothing and reports where the existing instance is.
        app.MapPost("/orders/{id}",
            Func<string, OrderRequest, Task<IResult>>(fun id request ->
                task {
                    if not (valid id) then
                        return invalid
                    else
                        match! orders.Value.Start id request with
                        | StartResult.Started ->
                            return Results.Accepted(
                                orderLocation id, {| id = id; started = true |})
                        | StartResult.AlreadyStarted status ->
                            return Results.Ok(
                                {| id = id; started = false; status = $"%A{status}" |})
                })) |> ignore

        // Where the instance is: the steps it waits on, or how it ended.
        app.MapGet("/orders/{id}",
            Func<string, Task<IResult>>(fun id ->
                task {
                    if not (valid id) then
                        return invalid
                    else
                        let! status = orders.Value.Status id
                        return Results.Ok({| id = id; status = $"%A{status}" |})
                })) |> ignore

        // Waits up to 15 seconds for the instance to end. The wait is in this
        // request only: the workflow continues when the wait gives up.
        app.MapGet("/orders/{id}/result",
            Func<string, Task<IResult>>(fun id ->
                task {
                    if not (valid id) then
                        return invalid
                    else
                        try
                            match! orders.Value.Result id (TimeSpan.FromSeconds 15.0) with
                            | WorkflowOutcome.Finished result ->
                                return Results.Ok({| outcome = "finished"; result = result |})
                            | WorkflowOutcome.Faulted error ->
                                return Results.Ok(
                                    {| outcome = "faulted"
                                       kind = $"%A{error.Kind}"
                                       error = error.Message |})
                            | WorkflowOutcome.Cancelled ->
                                return Results.Ok({| outcome = "cancelled" |})
                        with
                        | :? TimeoutException ->
                            return Results.Accepted(
                                orderLocation id, {| outcome = "still running" |})
                        | :? InvalidOperationException ->
                            return Results.NotFound()
                })) |> ignore

        app.Start()
        orders.Force() |> ignore
        printfn "Listening on %s" (String.Join(", ", app.Urls))
        app.WaitForShutdown()
        0
    finally
        api.Stop().Wait()
