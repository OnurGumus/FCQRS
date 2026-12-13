// A warehouse that stands in for another company's system. It runs in this
// process, but the workflow reaches it only over HTTP, so a trace shows the
// call leaving the workflow and arriving at the warehouse.
module Warehouse

open System
open System.IO
open System.Net.Http
open System.Net.Http.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Data.Sqlite
open Microsoft.Extensions.Logging

[<CLIMutable>]
type ReservationRequest = { IdempotencyKey: string; Item: string; Quantity: int }

[<CLIMutable>]
type ReservationReply = { ReservationId: string }

// The warehouse commits the reservation and its key in one insert, independently
// of the workflow journal. Concurrent calls with the same key can only insert once.
let private store (connection: string) (log: ILogger) (request: ReservationRequest) =
    use db = new SqliteConnection(connection)
    db.Open()
    use command = db.CreateCommand()
    command.CommandText <- """
        INSERT INTO reservations (key, item, quantity, id)
        VALUES ($key, $item, $quantity, $id)
        ON CONFLICT(key) DO NOTHING"""
    let id = $"r-{Guid.NewGuid():N}"
    command.Parameters.AddWithValue("$key", request.IdempotencyKey) |> ignore
    command.Parameters.AddWithValue("$item", request.Item) |> ignore
    command.Parameters.AddWithValue("$quantity", request.Quantity) |> ignore
    command.Parameters.AddWithValue("$id", id) |> ignore
    if command.ExecuteNonQuery() = 1 then
        log.LogInformation("Reserved {Quantity} of {Item} as {ReservationId}", request.Quantity, request.Item, id)
        Results.Ok { ReservationId = id }
    else
        command.CommandText <- """
            SELECT id FROM reservations
            WHERE key = $key AND item = $item AND quantity = $quantity"""
        match command.ExecuteScalar() with
        | :? string as original -> Results.Ok { ReservationId = original }
        | _ -> Results.Conflict {| error = "This key already identifies a different reservation." |}

let mapEndpoints (app: WebApplication) =
    let path = Path.Combine(AppContext.BaseDirectory, "warehouse.db")
    let connection = SqliteConnectionStringBuilder(DataSource = path).ToString()
    use db = new SqliteConnection(connection)
    db.Open()
    use create = db.CreateCommand()
    create.CommandText <- """
        CREATE TABLE IF NOT EXISTS reservations (
            key TEXT PRIMARY KEY NOT NULL, item TEXT NOT NULL,
            quantity INTEGER NOT NULL, id TEXT NOT NULL UNIQUE)"""
    create.ExecuteNonQuery() |> ignore
    app.MapPost("/warehouse/reservations",
        Func<ReservationRequest, ILoggerFactory, IResult>(fun request logging ->
            if String.IsNullOrWhiteSpace request.IdempotencyKey || String.IsNullOrWhiteSpace request.Item then
                Results.BadRequest {| error = "A reservation requires an idempotency key and an item." |}
            else
                store connection (logging.CreateLogger "Warehouse") request))
    |> ignore

// The caller's side: reserves stock and returns the reservation's ID.
let reserve (http: HttpClient) key item quantity (cancel: CancellationToken) : Task<string> =
    task {
        use! response =
            http.PostAsJsonAsync(
                "/warehouse/reservations",
                { IdempotencyKey = key; Item = item; Quantity = quantity },
                cancel)
        response.EnsureSuccessStatusCode() |> ignore
        let! reply = response.Content.ReadFromJsonAsync<ReservationReply>(cancel)
        return reply.ReservationId
    }
