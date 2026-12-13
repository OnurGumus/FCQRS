# Order workflow with telemetry

An order workflow behind HTTP endpoints, in F#. It sends its traces, metrics, and logs over OTLP to
an Aspire dashboard. The program grows in stages, one workflow concept per stage.

## Run it

```bash
dotnet run --project samples/workflows/orders -c Release
```

The program targets .NET 11, listens on `http://localhost:5080` and exports to
`http://localhost:4317`. Both addresses are set in `Properties/launchSettings.json`.

The workflow journal is `bin/Release/net11.0/orders.db` under the sample directory. The warehouse
keeps its reservations in `warehouse.db` beside it. Keep both files when restarting. To start
the sample from scratch, stop it and remove both files. Let running orders finish before changing
the workflow body, since a change to the recorded sequence of steps can park an instance.

## Open the dashboard

To run the dashboard locally without a login, bind both ports to the loopback address and
open `http://127.0.0.1:18888` after starting the container.

```bash
docker run --rm -d --name aspire-dashboard -p 127.0.0.1:18888:18888 -p 127.0.0.1:4317:18889 \
  -e DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true \
  mcr.microsoft.com/dotnet/aspire-dashboard:latest
```

## Stage 1: one activity

`Order.fs` defines the workflow `order` with one step, the activity `reserve-stock`. The activity
calls the warehouse, which is an endpoint in this same process that the workflow reaches over HTTP.

Start an order, wait for its result, and read its status:

```bash
curl -X POST localhost:5080/orders/o-1 -H 'Content-Type: application/json' \
  -d '{"customer":"ada","item":"widget","quantity":2,"unitPrice":40}'
curl localhost:5080/orders/o-1/result
curl localhost:5080/orders/o-1
```

The start replies `{"id":"o-1","started":true}` once the start is stored. The result is the
reservation's ID, and the status is `Completed`.

Send the same start again. It replies `"started":false` and the warehouse is not called again.
Order IDs must be non-blank and cannot contain `~` or `#`.

`Retry.once` gives the warehouse call 30 seconds. If the process stops after the warehouse reserved
stock but before FCQRS stored the result, recovery can repeat the call. The warehouse stores the
step's `IdempotencyKey` with the reservation in one insert. A repeated call for the same item and
quantity returns the original reservation ID. Reusing the key for different stock returns HTTP 409.
A timeout can leave a reservation in the warehouse, so a real application must reconcile that
outcome before placing a replacement order.

In the dashboard, select the resource `orders`.

- **Traces.** The trace `POST /orders/{id}` with seven spans is the whole order:

  ```text
  POST /orders/{id}
    Workflow.Start:order
    Step:reserve-stock
      Attempt:reserve-stock
        HTTP POST                        the workflow's HttpClient
          POST /warehouse/reservations   the warehouse's endpoint
    Workflow.End:order
  ```

  The workflow stored the trace context of the request that started it, so its spans join that
  request's trace. Each workflow span carries `fcqrs.workflow.name`, `fcqrs.workflow.id`, and, for a
  step, `fcqrs.workflow.step.path` and `fcqrs.workflow.step.name`.
- **Metrics.** The meter `FCQRS.Workflow` has `fcqrs.workflow.started`, `fcqrs.workflow.finished`,
  `fcqrs.workflow.running`, and `fcqrs.workflow.step.duration`.
- **Structured logs.** Four lines link to the trace. Three are the workflow's progress, in the
  category `FCQRS.MessageFlow`:

  ```text
  Workflow order o-1 started
  Reserved 2 of widget as r-…                              the warehouse's own line
  Workflow order o-1 completed step 0 reserve-stock (Activity)
  Workflow order o-1 finished
  ```

  Open a workflow line's details: its scope names the workflow, the instance, and the step as
  `fcqrs.workflow.name`, `fcqrs.workflow.id`, `fcqrs.workflow.step.path`, and
  `fcqrs.workflow.step.name`. `Telemetry.fs` sets `IncludeScopes` to export them.
