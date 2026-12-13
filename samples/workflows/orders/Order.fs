module Order

open System
open System.Threading
open System.Threading.Tasks
open FCQRS.Workflows

// What the workflow is started with. FCQRS stores it in the journal, so its
// fields are a persistent contract.
[<CLIMutable>]
type OrderRequest =
    { Customer: string
      Item: string
      Quantity: int
      UnitPrice: decimal }

// What the workflow returns. It is stored too.
type OrderResult = { Reservation: string }

// The external system the workflow calls.
type IWarehouse =
    abstract Reserve:
        key: string * item: string * quantity: int * cancel: CancellationToken -> Task<string>

// "order" is stored in every instance's persistence ID. It must not change,
// and it must differ from every aggregate and saga name.
let definition (warehouse: IWarehouse) =
    Workflow.define "order" (fun (request: OrderRequest) -> workflow {
        // Keep the stored step name stable. If the warehouse commits before FCQRS
        // stores the result, recovery can repeat the call with the same key.
        let! reservation =
            activity "reserve-stock" (Retry.once (TimeSpan.FromSeconds 30.0)) (fun attempt ->
                warehouse.Reserve(
                    attempt.IdempotencyKey, request.Item, request.Quantity, attempt.Cancellation))

        return { Reservation = reservation }
    })
