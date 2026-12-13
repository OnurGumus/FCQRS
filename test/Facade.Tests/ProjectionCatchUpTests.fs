module ProjectionCatchUpTests

open System
open System.Data
open System.Data.Common
open System.IO
open System.Threading
open System.Threading.Tasks
open Akka.Persistence.Query
open Expecto
open Microsoft.Data.Sqlite
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging.Abstractions
open FCQRS
open FCQRS.Common
open FCQRS.FSharp
open FCQRS.Model.Data
open FCQRS.ProjectionStorage
open FCQRS.Projections

type CatchUpEvent = Added of int

type BookkeepingCommand = Open
type BookkeepingEvent = Opened
type BookkeepingState = Closed

type CausalOriginCommand = Begin
type CausalOriginEvent = Begun
type CausalFollowUpCommand = FollowUp
type CausalFollowUpEvent = FollowedUp
type CausalRelayState = Relaying
type TallyCommand = Tally of int
type TallyEvent = Tallied of int

let private wait (work: Task) =
    work.WaitAsync(TimeSpan.FromSeconds 20.0).GetAwaiter().GetResult()

let private signal () = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

let private execute (connection: DbConnection) (transaction: DbTransaction option) sql parameters =
    use command = TestDatabases.command connection transaction sql parameters
    command.ExecuteNonQuery() |> ignore

/// Two databases, the journal's and the read model's: SQLite files, or databases on `server`. With
/// `snapshotReads`, a SQL Server read takes the last committed version of a row instead of waiting
/// for its writer, as a PostgreSQL read does.
type private Fixture(server: TestDatabases.Server option, ?readJournalOverride: string, ?snapshotReads: bool) =
    let suffix = Guid.NewGuid().ToString("N")
    let journalPath = Path.Combine(Path.GetTempPath(), $"fcqrs-catchup-journal-{suffix}.db")
    let projectionPath = Path.Combine(Path.GetTempPath(), $"fcqrs-catchup-read-{suffix}.db")
    let journalDatabase = "catchup_j_" + suffix
    let projectionDatabase = "catchup_p_" + suffix
    let connectionString database =
        match server with
        | Some server -> TestDatabases.connectionString server database
        | None -> $"Data Source={database};Pooling=False;Default Timeout=5"
    let journalString = connectionString (if server.IsSome then journalDatabase else journalPath)
    let projectionString = connectionString (if server.IsSome then projectionDatabase else projectionPath)
    let connection (text: string) : DbConnection =
        match server with
        | Some server -> server.Kind.Connect text
        | None -> new SqliteConnection(text)
    do
        match server with
        | None -> ()
        | Some server ->
            TestDatabases.createDatabase server journalDatabase (defaultArg snapshotReads false)
            TestDatabases.createDatabase server projectionDatabase (defaultArg snapshotReads false)
    let api =
        let configuration = VerifySerialization.configuration()
        readJournalOverride |> Option.iter (fun value ->
            configuration.AddInMemoryCollection(
                [ Collections.Generic.KeyValuePair<string, string | null>("config:akka:persistence:query:journal:sql:connection-string", value) ])
            |> ignore)
        Fcqrs.actor (configuration.Build()) NullLoggerFactory.Instance
            (Some(Fcqrs.connect
                (match server with Some server -> server.Kind.DBType | None -> FCQRS.Actor.DBType.Sqlite)
                journalString)) ("CatchUp" + suffix)
    let counter =
        Fcqrs.aggregate api
            { Name = "CatchUpCounter"
              Initial = 0
              Decide = fun (command: Command<int>) _ -> PersistEvent(Added command.CommandDetails)
              Fold = fun (event: Event<CatchUpEvent>) state -> let (Added amount) = event.EventDetails in state + amount
              Snapshots = NoSnapshots
              Passivation = PassivationPolicy.Default }
    do
        Fcqrs.wireSagaStarters api []
        use read = connection projectionString
        read.Open()
        execute read None
            $"CREATE TABLE applied_events (persistence_id {TestDatabases.textType (server |> Option.map _.Kind)} NOT NULL, sequence_nr {TestDatabases.bigintType (server |> Option.map _.Kind)} NOT NULL, amount INTEGER NOT NULL)" []
    let capturesGate = obj ()
    let mutable capturesClosed = 0
    let captureWaiters = ResizeArray<int * TaskCompletionSource>()
    let journalConnection () =
        let journal = connection journalString
        // Capture owns a fresh connection and closes it after consuming the
        // snapshot reader. Factory-validation connections are never opened.
        journal.StateChange.Add(fun changed ->
            if changed.OriginalState = ConnectionState.Open && changed.CurrentState = ConnectionState.Closed then
                lock capturesGate (fun () ->
                    capturesClosed <- capturesClosed + 1
                    for target, waiter in captureWaiters do
                        if capturesClosed >= target then waiter.TrySetResult() |> ignore))
        journal
    let store =
        SqlProjectionStore(
            (match server with Some server -> server.Kind.Dialect | None -> ProjectionSqlDialect.Sqlite),
            Func<DbConnection>(journalConnection),
            Func<DbConnection>(fun () -> connection projectionString))
    member _.Api = api
    member _.Store = store
    member _.WaitForCaptures(count) : Task =
        lock capturesGate (fun () ->
            if capturesClosed >= count then Task.CompletedTask
            else
                let completed = signal ()
                captureWaiters.Add((count, completed))
                completed.Task)
    member _.OpenJournal() =
        let journal = connection journalString
        journal.Open()
        journal
    /// Opens a journal transaction that copies one journal row as sequence number 2 of its
    /// persistence ID and leaves it uncommitted: the copy takes a journal number now and commits
    /// whenever the caller commits the transaction. The copied real payload keeps the plugin's
    /// serializer and manifest. `filter` selects the copied row: a condition, or "" for any row.
    member _.HoldInsert(filter: string) : DbConnection * DbTransaction =
        let kind =
            match server with
            | Some server -> server.Kind
            | None -> invalidOp "Holding a journal insert needs a database server."
        let journal = connection journalString
        journal.Open()
        let transaction = journal.BeginTransaction()
        let quoteName name = match kind with TestDatabases.SqlServer -> "[" + name + "]" | _ -> "\"" + name + "\""
        use columnsCommand = journal.CreateCommand()
        columnsCommand.Transaction <- transaction
        // A binary collation makes SQL Server's catalog names case-sensitive, and they are upper case.
        columnsCommand.CommandText <-
            match kind with
            | TestDatabases.Oracle -> "SELECT COLUMN_NAME FROM USER_TAB_COLUMNS WHERE TABLE_NAME = 'journal' AND COLUMN_NAME <> 'ordering' ORDER BY COLUMN_ID"
            | _ ->
                let schema = match kind with TestDatabases.SqlServer -> "dbo" | _ -> "public"
                $"SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{schema}' AND TABLE_NAME = 'journal' AND COLUMN_NAME <> 'ordering' ORDER BY ORDINAL_POSITION"
        let columns = ResizeArray<string>()
        do
            use reader = columnsCommand.ExecuteReader()
            while reader.Read() do columns.Add(reader.GetString 0)
        let quoted = columns |> Seq.map quoteName |> String.concat ", "
        let values = columns |> Seq.map (function "sequence_number" -> "2" | name -> quoteName name) |> String.concat ", "
        let where = if filter = "" then "" else " WHERE " + filter
        let insert =
            match kind with
            | TestDatabases.PostgreSql -> $"INSERT INTO journal ({quoted}) SELECT {values} FROM journal{where} LIMIT 1"
            | TestDatabases.SqlServer -> $"INSERT INTO journal ({quoted}) SELECT TOP 1 {values} FROM journal{where}"
            | TestDatabases.Oracle -> $"INSERT INTO journal ({quoted}) SELECT {values} FROM journal{where} FETCH FIRST 1 ROWS ONLY"
        execute journal (Some transaction) insert []
        journal, transaction
    member _.Send(id, amount) =
        counter.Send (Fcqrs.newCid()) (Fcqrs.aggregateId id) amount (fun _ -> true)
        |> fun work -> Async.RunSynchronously(work, 20000)
        |> ignore
    member _.Options(name) =
        let options = TransactionalProjectionOptions(name, store)
        options.PollInterval <- TimeSpan.FromMilliseconds 50.0
        options.CatchUpTimeout <- TimeSpan.FromSeconds 10.0
        options.BatchSize <- 2
        options
    member _.Apply(connection: DbConnection) (transaction: DbTransaction) (envelope: EventEnvelope) =
        match envelope.Event with
        | :? Event<CatchUpEvent> as event ->
            let (Added amount) = event.EventDetails
            execute connection (Some transaction)
                "INSERT INTO applied_events (persistence_id, sequence_nr, amount) VALUES (@pid, @seq, @amount)"
                [ "@pid", box envelope.PersistenceId; "@seq", box envelope.SequenceNr; "@amount", box amount ]
        | _ -> ()
        Task.CompletedTask
    member _.Scalar(sql: string) =
        use read = connection projectionString
        read.Open()
        use command = TestDatabases.command read None sql []
        Convert.ToInt64(command.ExecuteScalar())
    interface IDisposable with
        member _.Dispose() =
            wait (api.Stop())
            match server with
            | None ->
                for database in [ journalPath; projectionPath ] do
                    for path in [ database; database + "-wal"; database + "-shm" ] do
                        if File.Exists path then File.Delete path
            | Some server ->
                TestDatabases.dropDatabase server journalDatabase
                TestDatabases.dropDatabase server projectionDatabase

let private allAggregates server =
    use fixture = new Fixture(server)
    fixture.Send("first", 2)
    fixture.Send("second", 3)
    fixture.Send("first", 5)
    use projection = Fcqrs.transactionalProjection fixture.Api (fixture.Options "all-aggregates") fixture.Apply
    wait (projection.CatchUpAsync())
    Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 3L "catch-up includes every aggregate captured from the journal"
    Expect.equal (fixture.Scalar "SELECT SUM(amount) FROM applied_events") 10L "completion follows committed read-model updates"
    fixture.Send("third", 7)
    wait (projection.CatchUpAsync())
    Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 4L "subsequent barriers discover new persistence IDs"

let private rollbackAndRecovery =
    testCase "catch-up: failed transactions roll back and a restarted projection replays them"
    <| fun _ ->
        use fixture = new Fixture(None)
        fixture.Send("rollback", 9)
        let failed = signal ()
        let brokenHandler connection transaction envelope =
            task {
                do! fixture.Apply connection transaction envelope
                failed.TrySetResult() |> ignore
                return raise (InvalidOperationException("deliberate transactional failure"))
            } :> Task
        let broken = Fcqrs.transactionalProjection fixture.Api (fixture.Options "recoverable") brokenHandler
        try
            let barrier = broken.CatchUpAsync()
            wait failed.Task
            try wait barrier with :? InvalidOperationException -> ()
            Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 0L "neither app writes nor checkpoint may survive the failed transaction"
        finally
            broken.Dispose()
        use recovered = Fcqrs.transactionalProjection fixture.Api (fixture.Options "recoverable") fixture.Apply
        wait (recovered.CatchUpAsync())
        Expect.equal (fixture.Scalar "SELECT SUM(amount) FROM applied_events") 9L "the uncommitted event is replayed after restart"
        recovered.Dispose()
        use resumed = Fcqrs.transactionalProjection fixture.Api (fixture.Options "recoverable") fixture.Apply
        wait (resumed.CatchUpAsync())
        Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 1L "a committed checkpoint prevents replaying completed writes"

// The schedule dispatcher keeps its index with startOwned. One failed transaction must not stop the
// index until the process restarts, as it stops a projection made with `start`.
let private ownedRetries =
    testCase "catch-up: a projection FCQRS keeps for itself retries a failed transaction instead of stopping"
    <| fun _ ->
        use fixture = new Fixture(None)
        fixture.Send("owned", 4)
        let calls = ref 0
        let flaky connection transaction envelope =
            task {
                do! fixture.Apply connection transaction envelope
                if Interlocked.Increment(&calls.contents) = 1 then
                    return raise (InvalidOperationException("deliberate transient failure"))
            } :> Task
        use owned = FCQRS.Projections.startOwned fixture.Api (fixture.Options "owned") flaky
        try wait (owned.CatchUpAsync()) with :? InvalidOperationException -> ()
        wait (owned.CatchUpAsync())
        Expect.isFalse owned.Completion.IsCompleted "the projection keeps running after the failure"
        Expect.equal (fixture.Scalar "SELECT SUM(amount) FROM applied_events") 4L "the retried transaction applies the event once"

let private cancellationAndDispose =
    testCase "catch-up: caller cancellation and projection disposal release pending waits"
    <| fun _ ->
        use fixture = new Fixture(None)
        fixture.Send("blocked", 1)
        let entered = signal ()
        let release = signal ()
        let disposalEntered = signal ()
        let disposalRelease = signal ()
        let handler connection transaction (envelope: EventEnvelope) =
            task {
                match envelope.Event with
                | :? Event<CatchUpEvent> as event when event.EventDetails = Added 2 ->
                    disposalEntered.TrySetResult() |> ignore
                    do! disposalRelease.Task
                | _ ->
                    entered.TrySetResult() |> ignore
                    do! release.Task
                do! fixture.Apply connection transaction envelope
            } :> Task
        use projection = Fcqrs.transactionalProjection fixture.Api (fixture.Options "canceled") handler
        try
            wait entered.Task
            use alreadyCanceled = new CancellationTokenSource()
            alreadyCanceled.Cancel()
            let early = projection.CatchUpAsync(alreadyCanceled.Token)
            try wait early with :? OperationCanceledException -> ()
            Expect.isTrue early.IsCanceled "an already-canceled caller cannot succeed"
            use cancellation = new CancellationTokenSource()
            let canceled = projection.CatchUpAsync(cancellation.Token)
            let surviving = projection.CatchUpAsync()
            cancellation.Cancel()
            try wait canceled with :? OperationCanceledException -> ()
            Expect.isTrue canceled.IsCanceled "cancellation releases the individual waiting caller"
            Expect.isFalse surviving.IsCompleted "another caller continues waiting for the transaction"
            release.TrySetResult() |> ignore
            wait surviving
            Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 1L "caller cancellation does not cancel projection work"
            fixture.Send("blocked", 2)
            wait disposalEntered.Task
            let pendingAtDisposal = projection.CatchUpAsync()
            projection.Dispose()
            try wait pendingAtDisposal with :? OperationCanceledException -> () | :? ObjectDisposedException -> ()
            Expect.isFalse pendingAtDisposal.IsCompletedSuccessfully "disposal releases an incomplete wait without claiming success"
            let rejected =
                try
                    let stopped = projection.CatchUpAsync()
                    try wait stopped with :? OperationCanceledException -> () | :? ObjectDisposedException -> ()
                    not stopped.IsCompletedSuccessfully
                with :? ObjectDisposedException -> true
            Expect.isTrue rejected "disposed projections cannot acknowledge new barriers"
        finally
            release.TrySetResult() |> ignore
            disposalRelease.TrySetResult() |> ignore

let private deletedHistory =
    testCase "catch-up: a deleted sequence cannot be mistaken for a completed prefix"
    <| fun _ ->
        use fixture = new Fixture(None)
        fixture.Send("missing", 1)
        fixture.Send("missing", 2)
        use journal = fixture.OpenJournal()
        execute journal None "DELETE FROM journal WHERE sequence_number = 1" []
        use projection = Fcqrs.transactionalProjection fixture.Api (fixture.Options "deleted") fixture.Apply
        let barrier = projection.CatchUpAsync()
        try wait barrier with :? InvalidOperationException -> ()
        Expect.isTrue barrier.IsFaulted "an incomplete retained history faults the barrier"
        Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 0L "the projection does not advance past the missing first event"

let private fixedBoundary =
    testCase "catch-up: the captured boundary excludes later persisted events"
    <| fun _ ->
        use fixture = new Fixture(None)
        let firstEntered = signal ()
        let releaseFirst = signal ()
        let laterEntered = signal ()
        let releaseLater = signal ()
        let handler connection transaction (envelope: EventEnvelope) =
            task {
                match envelope.Event with
                | :? Event<CatchUpEvent> as event ->
                    match event.EventDetails with
                    | Added 1 ->
                        firstEntered.TrySetResult() |> ignore
                        do! releaseFirst.Task
                    | Added 2 ->
                        laterEntered.TrySetResult() |> ignore
                        do! releaseLater.Task
                    | _ -> ()
                | _ -> ()
                do! fixture.Apply connection transaction envelope
            } :> Task
        let options = fixture.Options "fixed"
        options.PollInterval <- TimeSpan.FromHours 1.0
        use projection = Fcqrs.transactionalProjection fixture.Api options handler
        try
            wait (projection.CatchUpAsync())
            wait (fixture.WaitForCaptures 2)
            fixture.Send("fixed", 1)
            let firstBoundary = projection.CatchUpAsync()
            // Both startup captures are finished and the background poll is
            // parked. This handler can only belong to firstBoundary's snapshot.
            wait firstEntered.Task
            fixture.Send("fixed", 2)
            releaseFirst.TrySetResult() |> ignore
            wait firstBoundary
            let secondBoundary = projection.CatchUpAsync()
            wait laterEntered.Task
            Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 1L "the first wait completes while a later transaction remains blocked"
            Expect.isFalse secondBoundary.IsCompleted "a new barrier includes the later event"
            releaseLater.TrySetResult() |> ignore
            wait secondBoundary
        finally
            releaseFirst.TrySetResult() |> ignore
            releaseLater.TrySetResult() |> ignore

let private wrongJournalSource =
    testCase "catch-up: a reader pointed at another database is rejected"
    <| fun _ ->
        let wrongConnection = "Data Source=:memory:"
        use fixture = new Fixture(None, readJournalOverride = wrongConnection)
        let wrongStore =
            SqlProjectionStore(ProjectionSqlDialect.Sqlite,
                Func<DbConnection>(fun () -> new SqliteConnection(wrongConnection)))
        let options = TransactionalProjectionOptions("wrong-source", wrongStore)
        Expect.throwsT<ArgumentException>
            (fun () ->
                use _projection = Fcqrs.transactionalProjection fixture.Api options fixture.Apply
                ())
            "the capture store and read journal cannot agree on a different database from the write journal"

let private timeoutIsolation =
    testCase "catch-up: timeout bounds one waiter without stopping the projection"
    <| fun _ ->
        use fixture = new Fixture(None)
        fixture.Send("shutdown", 1)
        let entered = signal ()
        let release = signal ()
        let handler connection transaction envelope =
            task {
                entered.TrySetResult() |> ignore
                do! release.Task
                do! fixture.Apply connection transaction envelope
            } :> Task
        let options = fixture.Options "shutdown"
        options.CatchUpTimeout <- TimeSpan.FromMilliseconds 500.0
        use projection = Fcqrs.transactionalProjection fixture.Api options handler
        try
            wait entered.Task
            let timedOut = projection.CatchUpAsync()
            try wait timedOut with :? TimeoutException -> ()
            Expect.isTrue timedOut.IsFaulted "an incomplete transaction causes a bounded timeout"
            Expect.isFalse projection.Completion.IsCompleted "one caller timing out does not stop projection work"
            release.TrySetResult() |> ignore
            wait (projection.CatchUpAsync())
            Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 1L "a later waiter sees the transaction complete"
        finally
            release.TrySetResult() |> ignore
            projection.Dispose()
            wait projection.Completion

let private actorShutdown =
    testCase "catch-up: actor-system shutdown cancels an incomplete wait"
    <| fun _ ->
        use fixture = new Fixture(None)
        fixture.Send("shutdown", 1)
        let entered = signal ()
        let release = signal ()
        let handler connection transaction envelope =
            task {
                entered.TrySetResult() |> ignore
                do! release.Task
                do! fixture.Apply connection transaction envelope
            } :> Task
        use projection = Fcqrs.transactionalProjection fixture.Api (fixture.Options "shutdown") handler
        try
            wait entered.Task
            let pending = projection.CatchUpAsync()
            wait (fixture.Api.Stop())
            try wait pending with :? OperationCanceledException -> ()
            Expect.isTrue pending.IsCanceled "actor-system shutdown releases the incomplete wait without claiming success"
        finally
            release.TrySetResult() |> ignore
            projection.Dispose()
            wait projection.Completion

type HostedCatchUpAggregate() =
    inherit FCQRS.CSharp.Aggregate<int, int, int>()
    override _.InitialState = 0
    override _.EntityName = "HostedCatchUp"
    override _.HandleCommand(command, state) = PersistEvent(state + command.CommandDetails)
    override _.ApplyEvent(event, _) = event.EventDetails

type HostedCatchUpResult() =
    member val Completed = false with get, set

type HostedCatchUpWorker(handler: FCQRS.CSharp.Handler<int, int>, projection: IProjection, result: HostedCatchUpResult) =
    interface IHostedService with
        member _.StartAsync(ct) =
            task {
                let! reply = handler.Invoke(Func<int, bool>(fun _ -> true), FCQRS.CSharp.Values.NewCID(), FCQRS.CSharp.Values.CreateAggregateId "hosted", 42)
                Expect.equal reply.EventDetails 42 "the constructor-injected aggregate handler is ready at startup"
                do! projection.CatchUpAsync(ct)
                result.Completed <- true
            } :> Task
        member _.StopAsync(_) = Task.CompletedTask

let private hostedProjectionInjection =
    testCase "catch-up: hosted services can inject IProjection before startup and await committed writes"
    <| fun _ ->
        let database = Path.Combine(Path.GetTempPath(), $"fcqrs-hosted-catchup-{Guid.NewGuid():N}.db")
        let connectionString = $"Data Source={database};Pooling=False"
        let factory = Func<DbConnection>(fun () -> new SqliteConnection(connectionString))
        do
            use connection = factory.Invoke()
            connection.Open()
            execute connection None "CREATE TABLE hosted_applied (amount INTEGER NOT NULL)" []
        let options = TransactionalProjectionOptions("hosted", SqlProjectionStore(ProjectionSqlDialect.Sqlite, factory))
        let result = HostedCatchUpResult()
        let builder = HostBuilder()
        builder.ConfigureServices(Action<HostBuilderContext, IServiceCollection>(fun _ services ->
            services
                .AddFcqrs(connectionString, "HostedCatchUpTest")
                .AddAggregate<HostedCatchUpAggregate, int, int, int>()
                .AddTransactionalProjection(options,
                    Func<DbConnection, DbTransaction, EventEnvelope, Task>(fun connection transaction envelope ->
                        match envelope.Event with
                        | :? Event<int> as event ->
                            execute connection (Some transaction) "INSERT INTO hosted_applied (amount) VALUES (@amount)" [ "@amount", box event.EventDetails ]
                        | _ -> ()
                        Task.CompletedTask))
            |> ignore
            services.AddSingleton<HostedCatchUpResult>(result) |> ignore
            services.AddHostedService<HostedCatchUpWorker>() |> ignore))
        |> ignore
        use host = builder.Build()
        try
            wait (host.StartAsync())
            Expect.isTrue result.Completed "the injected IProjection catches up during hosted-service startup"
            use connection = factory.Invoke()
            connection.Open()
            use command = connection.CreateCommand()
            command.CommandText <- "SELECT SUM(amount) FROM hosted_applied"
            Expect.equal (Convert.ToInt64(command.ExecuteScalar())) 42L "CatchUpAsync observes the host projection's committed transaction"
        finally
            wait (host.StopAsync())
            for path in [ database; database + "-wal"; database + "-shm" ] do
                if File.Exists path then File.Delete path

let private keyedProjection =
    testCase "catch-up: a keyed transactional projection runs beside the host's projection, and a name registers once"
    <| fun _ ->
        let database = Path.Combine(Path.GetTempPath(), $"fcqrs-keyed-catchup-{Guid.NewGuid():N}.db")
        let connectionString = $"Data Source={database};Pooling=False"
        let factory = Func<DbConnection>(fun () -> new SqliteConnection(connectionString))
        do
            use connection = factory.Invoke()
            connection.Open()
            execute connection None "CREATE TABLE main_applied (amount INTEGER NOT NULL)" []
            execute connection None "CREATE TABLE keyed_applied (amount INTEGER NOT NULL)" []
        let store = SqlProjectionStore(ProjectionSqlDialect.Sqlite, factory)
        let into (table: string) =
            Func<DbConnection, DbTransaction, EventEnvelope, Task>(fun connection transaction envelope ->
                match envelope.Event with
                | :? Event<int> as event ->
                    execute connection (Some transaction) $"INSERT INTO {table} (amount) VALUES (@amount)" [ "@amount", box event.EventDetails ]
                | _ -> ()
                Task.CompletedTask)
        let register (services: IServiceCollection) =
            services
                .AddFcqrs(connectionString, "KeyedCatchUpTest")
                .AddAggregate<HostedCatchUpAggregate, int, int, int>()
                .AddTransactionalProjection(TransactionalProjectionOptions("main", store), into "main_applied")
                .AddKeyedTransactionalProjection(TransactionalProjectionOptions("keyed", store), into "keyed_applied")
        // Two projections with one name would share their stored progress.
        for what, name in [ "the main projection's name", "main"; "a keyed projection's name", "keyed" ] do
            Expect.throwsT<InvalidOperationException>
                (fun () -> ignore ((register (ServiceCollection())).AddKeyedTransactionalProjection(TransactionalProjectionOptions(name, store), into "keyed_applied")))
                $"{what} is refused a second time"
        let builder = HostBuilder()
        builder.ConfigureServices(Action<HostBuilderContext, IServiceCollection>(fun _ services -> register services |> ignore)) |> ignore
        use host = builder.Build()
        let sum (table: string) =
            use connection = factory.Invoke()
            connection.Open()
            use command = connection.CreateCommand()
            command.CommandText <- $"SELECT COALESCE(SUM(amount), 0) FROM {table}"
            Convert.ToInt64(command.ExecuteScalar())
        try
            wait (host.StartAsync())
            let handler = host.Services.GetRequiredService<FCQRS.CSharp.Handler<int, int>>()
            let keyed = host.Services.GetRequiredKeyedService<IProjection>("keyed")
            let main = host.Services.GetRequiredService<IProjection>()
            let cid = FCQRS.CSharp.Values.NewCID()
            // Subscribe before sending: the keyed projection publishes after it commits.
            use committed = keyed.Subscribe(cid, 1)
            let reply = (handler.Invoke(Func<int, bool>(fun _ -> true), cid, FCQRS.CSharp.Values.CreateAggregateId "keyed", 42)).Result
            Expect.equal reply.EventDetails 42 "the aggregate stored the event"
            wait (committed.Task.WaitAsync(TimeSpan.FromSeconds 30.0))
            Expect.equal (sum "keyed_applied") 42L "the keyed projection committed the event before notifying"
            wait (main.CatchUpAsync())
            Expect.equal (sum "main_applied") 42L "the main projection applied the same event"
            wait (keyed.CatchUpAsync())
            Expect.equal (sum "keyed_applied") 42L "the keyed projection applied it once"
        finally
            wait (host.StopAsync())
            for path in [ database; database + "-wal"; database + "-shm" ] do
                if File.Exists path then File.Delete path

let private sqlitePaths () =
    let suffix = Guid.NewGuid().ToString("N")
    suffix,
    Path.Combine(Path.GetTempPath(), $"fcqrs-catchup-journal-{suffix}.db"),
    Path.Combine(Path.GetTempPath(), $"fcqrs-catchup-read-{suffix}.db")

let private sqliteString (path: string) = $"Data Source={path};Pooling=False;Default Timeout=5"

let private sqliteScalar (path: string) (sql: string) =
    use connection = new SqliteConnection(sqliteString path)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- sql
    Convert.ToInt64(command.ExecuteScalar())

let private sqliteStore journalPath projectionPath =
    SqlProjectionStore(
        ProjectionSqlDialect.Sqlite,
        Func<DbConnection>(fun () -> new SqliteConnection(sqliteString journalPath)),
        Func<DbConnection>(fun () -> new SqliteConnection(sqliteString projectionPath)))

let private deleteDatabases paths =
    for database in paths do
        for path in [ database; database + "-wal"; database + "-shm" ] do
            if File.Exists path then File.Delete path

/// An aggregate whose every event starts a saga that stops at once. Sagas remember their entities
/// through Akka cluster sharding, which journals that bookkeeping beside the application's events.
let private bookkeepingAccounts api (name: string) =
    let accounts =
        Fcqrs.aggregate api
            { Name = name + "Account"
              Initial = 0
              Decide = fun (_: Command<BookkeepingCommand>) _ -> PersistEvent Opened
              Fold = fun (_: Event<BookkeepingEvent>) state -> state + 1
              Snapshots = NoSnapshots
              Passivation = PassivationPolicy.Default }
    let saga =
        Fcqrs.saga api
            { Name = name + "Saga"
              InitialData = ()
              Originator = accounts.Factory
              HandleEvent =
                fun event state ->
                    match event, state.State with
                    | :? Event<BookkeepingEvent>, None -> StateChangedEvent Closed
                    | _ -> UnhandledEvent
              ApplySideEffects = fun state _ -> match state.State with Closed -> StopSaga, []
              StartOn = fun (_: Event<BookkeepingEvent>) -> true
              Snapshots = NoSnapshots }
    Fcqrs.wireSagaStarters api [ saga ]
    accounts

let private shardingBookkeeping =
    testCase "catch-up: a new projection skips Akka's trimmed sharding history"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        // Sagas remember their entities through Akka cluster sharding, which journals that
        // bookkeeping under "/sharding/..." and deletes its early history after each snapshot.
        // Akka snapshots every 1000 updates by default; 10 trims the first rows after 30.
        let configuration =
            VerifySerialization.configuration()
                .AddInMemoryCollection(
                    [ Collections.Generic.KeyValuePair<string, string | null>("config:akka:cluster:sharding:snapshot-after", "10") ])
                .Build()
        let api =
            Fcqrs.actor configuration NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("Bookkeeping" + suffix)
        try
            let accounts = bookkeepingAccounts api "Bookkeeping"
            // Each correlation ID starts and stops its own saga.
            for _ in 1..40 do
                accounts.Send (Fcqrs.newCid ()) (Fcqrs.aggregateId "account") Open (fun _ -> true)
                |> fun work -> Async.RunSynchronously(work, 20000)
                |> ignore
            let firstShardRow () =
                sqliteScalar journalPath "SELECT COALESCE(MIN(sequence_number), 0) FROM journal WHERE persistence_id LIKE '/sharding/%'"
            let deadline = DateTime.UtcNow.AddSeconds 20.0
            while firstShardRow () <= 1L && DateTime.UtcNow < deadline do
                Thread.Sleep 100
            Expect.isGreaterThan (firstShardRow ()) 1L "Akka deleted the start of its sharding history"
            let applied = ref 0
            use projection =
                Fcqrs.transactionalProjection api (TransactionalProjectionOptions("bookkeeping", sqliteStore journalPath projectionPath))
                    (fun _ _ envelope ->
                        match envelope.Event with
                        | :? Event<BookkeepingEvent> -> Interlocked.Increment(&applied.contents) |> ignore
                        | _ -> ()
                        Task.CompletedTask)
            wait (projection.CatchUpAsync())
            Expect.equal applied.Value 40 "every aggregate event is projected"
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]

/// The coordinator of a remembered entity type journals under "/system/sharding/", and Akka trims
/// that history the way it trims a shard's.
let private coordinatorBookkeeping =
    testCase "catch-up: a new projection skips the sharding coordinator's trimmed history"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let api =
            Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("Coordinator" + suffix)
        try
            let accounts = bookkeepingAccounts api "Coordinator"
            accounts.Send (Fcqrs.newCid ()) (Fcqrs.aggregateId "account") Open (fun _ -> true)
            |> fun work -> Async.RunSynchronously(work, 20000)
            |> ignore
            // The coordinator stores a marker, then each shard it allocates.
            let coordinatorRows () =
                sqliteScalar journalPath "SELECT COUNT(*) FROM journal WHERE persistence_id LIKE '/system/sharding/%'"
            let deadline = DateTime.UtcNow.AddSeconds 20.0
            while coordinatorRows () < 2L && DateTime.UtcNow < deadline do
                Thread.Sleep 100
            Expect.isGreaterThanOrEqual (coordinatorRows ()) 2L "the coordinator journaled its bookkeeping"
            // Akka deletes the start of this history after its snapshots. With its default of a
            // snapshot every 1000 rows that takes thousands of process starts, so delete it here.
            (use journal = new SqliteConnection(sqliteString journalPath)
             journal.Open()
             execute journal None "DELETE FROM journal WHERE persistence_id LIKE '/system/sharding/%' AND sequence_number = 1" [])
            let handed = Collections.Concurrent.ConcurrentQueue<string>()
            use projection =
                Fcqrs.transactionalProjection api (TransactionalProjectionOptions("coordinator", sqliteStore journalPath projectionPath))
                    (fun _ _ envelope ->
                        handed.Enqueue envelope.PersistenceId
                        Task.CompletedTask)
            let failure =
                try
                    wait (projection.CatchUpAsync())
                    None
                with error ->
                    Some(error.GetBaseException().Message)
            Expect.equal failure None "the projection reads past the coordinator's missing history"
            Expect.isEmpty (handed |> Seq.filter (fun id -> id.Contains "/sharding/")) "no sharding bookkeeping reaches the handler"
            Expect.isTrue (handed |> Seq.exists (fun id -> id.StartsWith "CoordinatorAccount/")) "the aggregate's event is projected"
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]

let private causalNotification =
    testCase "catch-up: a correlation waiter wakes only after the event that caused a saga follow-up commits"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let api =
            Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("Causal" + suffix)
        try
            (use read = new SqliteConnection(sqliteString projectionPath)
             read.Open()
             execute read None "CREATE TABLE seen (kind TEXT NOT NULL)" [])
            // The follow-up's persistence ID sorts before the originator's.
            let followUps =
                Fcqrs.aggregate api
                    { Name = "CausalFollowUp"
                      Initial = 0
                      Decide = fun (_: Command<CausalFollowUpCommand>) _ -> PersistEvent FollowedUp
                      Fold = fun (_: Event<CausalFollowUpEvent>) state -> state + 1
                      Snapshots = NoSnapshots
                      Passivation = PassivationPolicy.Default }
            let origins =
                Fcqrs.aggregate api
                    { Name = "CausalOrigin"
                      Initial = 0
                      Decide = fun (_: Command<CausalOriginCommand>) _ -> PersistEvent Begun
                      Fold = fun (_: Event<CausalOriginEvent>) state -> state + 1
                      Snapshots = NoSnapshots
                      Passivation = PassivationPolicy.Default }
            // The saga's command reuses the originator's correlation ID.
            let relay =
                Fcqrs.saga api
                    { Name = "CausalRelay"
                      InitialData = ()
                      Originator = origins.Factory
                      HandleEvent =
                        fun event state ->
                            match event, state.State with
                            | :? Event<CausalOriginEvent>, None -> StateChangedEvent Relaying
                            | _ -> UnhandledEvent
                      ApplySideEffects =
                        fun state _ ->
                            match state.State with
                            | Relaying -> StopSaga, [ toAggregate followUps.Factory "follow-up" (box FollowUp) ]
                      StartOn = fun (_: Event<CausalOriginEvent>) -> true
                      Snapshots = NoSnapshots }
            Fcqrs.wireSagaStarters api [ relay ]
            let options = TransactionalProjectionOptions("causal", sqliteStore journalPath projectionPath)
            // Leave both events to the explicit catch-up below, so they share one snapshot.
            options.PollInterval <- TimeSpan.FromMinutes 10.0
            let handler (connection: DbConnection) (transaction: DbTransaction) (envelope: EventEnvelope) : Task =
                task {
                    let kind =
                        match envelope.Event with
                        | :? Event<CausalOriginEvent> -> Some "origin"
                        | :? Event<CausalFollowUpEvent> -> Some "follow-up"
                        | _ -> None
                    match kind with
                    | Some kind ->
                        // Keep the originator's event uncommitted long enough to observe an early wake.
                        if kind = "origin" then do! Task.Delay 1000
                        execute connection (Some transaction) "INSERT INTO seen (kind) VALUES (@kind)" [ "@kind", box kind ]
                    | None -> ()
                }
                :> Task
            use projection = Fcqrs.transactionalProjection api options handler
            wait (projection.CatchUpAsync())
            let waiting =
                Fcqrs.sendAwaiting (projection :> FCQRS.Query.ISubscribe<IMessageWithCID>)
                    origins (Fcqrs.newCid ()) (Fcqrs.aggregateId "origin") Begin (fun _ -> true)
                |> Async.StartAsTask
            let journaled () =
                sqliteScalar journalPath "SELECT COUNT(*) FROM journal WHERE persistence_id LIKE 'CausalOrigin/%' OR persistence_id LIKE 'CausalFollowUp/%'"
            let deadline = DateTime.UtcNow.AddSeconds 20.0
            while journaled () < 2L && DateTime.UtcNow < deadline do
                Thread.Sleep 50
            Expect.equal (journaled ()) 2L "the originator event and the saga follow-up are journaled"
            let catchUp = projection.CatchUpAsync()
            let reply = waiting.WaitAsync(TimeSpan.FromSeconds 20.0).GetAwaiter().GetResult()
            let originRows = sqliteScalar projectionPath "SELECT COUNT(*) FROM seen WHERE kind = 'origin'"
            wait catchUp
            Expect.equal reply.EventDetails Begun "sendAwaiting returns the command's event"
            Expect.equal originRows 1L "the command's own event was committed when the waiter woke"
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]

let private tallyAggregate api name =
    Fcqrs.aggregate api
        { Name = name
          Initial = 0
          Decide = fun (command: Command<TallyCommand>) _ -> let (Tally amount) = command.CommandDetails in PersistEvent(Tallied amount)
          Fold = fun (_: Event<TallyEvent>) state -> state + 1
          Snapshots = NoSnapshots
          Passivation = PassivationPolicy.Default }

let private heldWaiterOrder =
    testCase "catch-up: a held correlation waiter does not reorder other subscribers"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let api =
            Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("HeldOrder" + suffix)
        try
            let tallies = tallyAggregate api "HeldOrderTally"
            Fcqrs.wireSagaStarters api []
            let options = TransactionalProjectionOptions("held-order", sqliteStore journalPath projectionPath)
            // Leave both events to the explicit catch-up below, so they share one snapshot.
            options.PollInterval <- TimeSpan.FromMinutes 10.0
            use projection = Fcqrs.transactionalProjection api options (fun _ _ _ -> Task.CompletedTask)
            wait (projection.CatchUpAsync())
            let seen = Collections.Concurrent.ConcurrentQueue<int>()
            use _all =
                (projection :> FCQRS.Query.ISubscribe<IMessageWithCID>).Subscribe(fun (event: IMessageWithCID) ->
                    match event with
                    | :? Event<TallyEvent> as tally -> let (Tallied amount) = tally.EventDetails in seen.Enqueue amount
                    | _ -> ())
            // The first event has a correlation waiter; the second does not.
            let waiting =
                Fcqrs.sendAwaiting (projection :> FCQRS.Query.ISubscribe<IMessageWithCID>)
                    tallies (Fcqrs.newCid ()) (Fcqrs.aggregateId "tally") (Tally 1) (fun _ -> true)
                |> Async.StartAsTask
            let journaled () = sqliteScalar journalPath "SELECT COUNT(*) FROM journal WHERE persistence_id LIKE 'HeldOrderTally/%'"
            let deadline = DateTime.UtcNow.AddSeconds 20.0
            while journaled () < 1L && DateTime.UtcNow < deadline do
                Thread.Sleep 50
            Async.RunSynchronously(tallies.Send (Fcqrs.newCid ()) (Fcqrs.aggregateId "tally") (Tally 2) (fun _ -> true), 20000)
            |> ignore
            wait (projection.CatchUpAsync())
            waiting.WaitAsync(TimeSpan.FromSeconds 20.0).GetAwaiter().GetResult() |> ignore
            let deadline = DateTime.UtcNow.AddSeconds 5.0
            while seen.Count < 2 && DateTime.UtcNow < deadline do
                Thread.Sleep 50
            Expect.sequenceEqual (seen.ToArray()) [ 1; 2 ] "a subscriber without a correlation ID sees journal order"
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]

let private observedTimeout =
    testCase "catch-up: a sendAwaiting timeout leaves no unobserved task exception"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let configuration =
            VerifySerialization.configuration()
                .AddInMemoryCollection(
                    [ Collections.Generic.KeyValuePair<string, string | null>("config:akka:fcqrs:command-timeout", "3") ])
                .Build()
        let api =
            Fcqrs.actor configuration NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("ObservedTimeout" + suffix)
        let unobserved = ref 0
        let count =
            EventHandler<UnobservedTaskExceptionEventArgs>(fun _ args ->
                if args.Exception.InnerExceptions |> Seq.exists (fun error -> error :? TimeoutException) then
                    Interlocked.Increment(&unobserved.contents) |> ignore)
        TaskScheduler.UnobservedTaskException.AddHandler count
        try
            let tallies = tallyAggregate api "ObservedTimeoutTally"
            Fcqrs.wireSagaStarters api []
            let options = TransactionalProjectionOptions("observed-timeout", sqliteStore journalPath projectionPath)
            // The handler holds the event until the wait has timed out, so the notification never arrives.
            let held = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            use projection = Fcqrs.transactionalProjection api options (fun _ _ _ -> held.Task)
            wait (projection.CatchUpAsync())
            let outcome =
                try
                    try
                        Fcqrs.sendAwaiting (projection :> FCQRS.Query.ISubscribe<IMessageWithCID>)
                            tallies (Fcqrs.newCid ()) (Fcqrs.aggregateId "tally") (Tally 1) (fun _ -> true)
                        |> fun work -> Async.RunSynchronously(work, 20000)
                        |> ignore
                        None
                    with error -> Some(error.GetType())
                finally
                    held.TrySetResult() |> ignore
            // Finalizing a faulted task that nothing observed raises UnobservedTaskException.
            for _ in 1..5 do
                GC.Collect()
                GC.WaitForPendingFinalizers()
                Thread.Sleep 100
            Expect.equal outcome (Some typeof<TimeoutException>) "the wait timed out"
            Expect.equal unobserved.Value 0 "the timed-out wait was observed"
        finally
            TaskScheduler.UnobservedTaskException.RemoveHandler count
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]

let private nullCorrelationId =
    testCase "catch-up: a notification without a correlation ID is published"
    <| fun _ ->
        // Custom notifications from Projection.multi or the C# list handler can carry a null CID.
        let hubType =
            typeof<FCQRS.Query.ISubscribe<IMessageWithCID>>.Assembly
                .GetType("FCQRS.Query+Internal+NotificationHub`1", true)
            |> Unchecked.nonNull
            |> fun definition -> definition.MakeGenericType [| typeof<IMessageWithCID> |]
        let hub =
            Activator.CreateInstance(hubType, [| box 8; box NullLogger.Instance; box (TimeSpan.FromSeconds 5.0) |])
            |> Unchecked.nonNull
        let subscriptions = hub :?> FCQRS.Query.ISubscribe<IMessageWithCID>
        let received = ref 0
        use _all = subscriptions.Subscribe(fun _ -> Interlocked.Increment(&received.contents) |> ignore)
        use _waiter = subscriptions.Subscribe(Fcqrs.newCid (), 1)
        let publish =
            hubType.GetMethod(
                "Publish",
                Reflection.BindingFlags.Instance ||| Reflection.BindingFlags.Public ||| Reflection.BindingFlags.NonPublic
            )
            |> Unchecked.nonNull
        let notification = { new IMessageWithCID with member _.CID = Unchecked.defaultof<CID> }
        let outcome =
            try
                publish.Invoke(hub, [| box notification |]) |> ignore
                None
            with :? Reflection.TargetInvocationException as error ->
                error.InnerException |> Option.ofObj |> Option.map (fun inner -> inner.GetType().Name)
        Expect.isNone outcome "publishing a notification without a correlation ID does not throw"
        let deadline = DateTime.UtcNow.AddSeconds 5.0
        while received.Value < 1 && DateTime.UtcNow < deadline do
            Thread.Sleep 20
        Expect.equal received.Value 1 "the subscriber without a correlation ID receives it"

let private concurrentInstances server =
    use fixture = new Fixture(server)
    for amount in 1..8 do fixture.Send("shared", amount)
    use first = Fcqrs.transactionalProjection fixture.Api (fixture.Options "shared-name") fixture.Apply
    use second = Fcqrs.transactionalProjection fixture.Api (fixture.Options "shared-name") fixture.Apply
    wait (Task.WhenAll(first.CatchUpAsync(), second.CatchUpAsync()))
    Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 8L "same-name instances fence checkpoint advancement and apply each event once"
    Expect.equal (fixture.Scalar "SELECT SUM(amount) FROM applied_events") 36L "competing workers cannot duplicate read-model effects"

let private commitInversion server =
    use fixture = new Fixture(Some server, snapshotReads = true)
    fixture.Send("template", 1)
    use projection = Fcqrs.transactionalProjection fixture.Api (fixture.Options "commit-inversion") fixture.Apply
    wait (projection.CatchUpAsync())
    let delayed, transaction = fixture.HoldInsert ""
    use _delayed = delayed
    use transaction = transaction
    fixture.Send("commits-first", 2)
    wait (projection.CatchUpAsync())
    Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 2L "an uncommitted lower ordering does not block the committed snapshot"
    transaction.Commit()
    wait (projection.CatchUpAsync())
    Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 3L "the lower ordering that commits later is never skipped"

// The first full scan can already see a higher journal number while an earlier write is
// uncommitted. A catch-up immediately following that commit must include the earlier write.
let private commitDuringStartup server =
    use fixture = new Fixture(Some server, snapshotReads = true)
    fixture.Send("template", 1)
    let delayed, transaction = fixture.HoldInsert "persistence_id LIKE 'CatchUpCounter/%'"
    use _delayed = delayed
    use transaction = transaction
    fixture.Send("commits-first", 2)
    let options = fixture.Options "startup-inversion"
    options.PollInterval <- TimeSpan.FromHours 1.0
    use projection = Fcqrs.transactionalProjection fixture.Api options fixture.Apply
    wait (projection.CatchUpAsync())
    let count () = fixture.Scalar "SELECT COUNT(*) FROM applied_events"
    Expect.equal (count ()) 2L "startup applied only committed events"
    transaction.Commit()
    wait (projection.CatchUpAsync())
    Expect.equal (count ()) 3L "the first catch-up after commit found the lower journal number"

let private postgresAmbientSnapshot server =
    use fixture = new Fixture(Some server)
    fixture.Send("ambient", 1)
    let options = fixture.Options "ambient"
    options.PollInterval <- TimeSpan.FromHours 1.0
    use projection = Fcqrs.transactionalProjection fixture.Api options fixture.Apply
    wait (projection.CatchUpAsync())
    wait (fixture.WaitForCaptures 2)
    do
        let mutable transactionOptions = System.Transactions.TransactionOptions()
        transactionOptions.IsolationLevel <- System.Transactions.IsolationLevel.RepeatableRead
        transactionOptions.Timeout <- TimeSpan.FromSeconds 20.0
        use scope =
            new System.Transactions.TransactionScope(
                System.Transactions.TransactionScopeOption.RequiresNew, transactionOptions,
                System.Transactions.TransactionScopeAsyncFlowOption.Enabled)
        use oldJournal = fixture.OpenJournal()
        let journalCount () =
            use command = oldJournal.CreateCommand()
            command.CommandText <- "SELECT COUNT(*) FROM journal"
            Convert.ToInt64(command.ExecuteScalar())
        Expect.equal (journalCount ()) 1L "the caller's ambient transaction establishes an old snapshot"
        let writeOutsideScope =
            use _flow = ExecutionContext.SuppressFlow()
            Task.Run(Action(fun () -> fixture.Send("ambient", 2)))
        wait writeOutsideScope
        Expect.equal (journalCount ()) 1L "repeatable read remains stale after another actor write commits"
        wait (projection.CatchUpAsync())
        // Roll back the caller's scope. Catch-up must have committed its own
        // read-model transaction independently, while background polling is parked.
        ()
    Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 2L "catch-up captures fresh committed history independently of the caller's ambient snapshot"


// A projection started with Fcqrs.projection tracks each aggregate's sequence numbers, so an
// event that commits after later-numbered events still reaches its handler.
let private lateCommitProjection server =
    use fixture = new Fixture(Some server, snapshotReads = true)
    let seen = Collections.Concurrent.ConcurrentQueue<string * int64>()
    use projection =
        Fcqrs.projection fixture.Api
            (Projection.single FromStart (fun message ->
                match message with
                | :? Event<CatchUpEvent> as event -> seen.Enqueue(string event.Sender, ValueLens.Value event.Version)
                | _ -> ()))
    fixture.Send("template", 1)
    wait (projection.CatchUpAsync())
    // Takes a journal number and holds its commit while a later-numbered event commits.
    let delayed, transaction = fixture.HoldInsert ""
    use _delayed = delayed
    use transaction = transaction
    fixture.Send("commits-first", 2)
    wait (projection.CatchUpAsync())
    // Longer than Akka's global-offset reader waits for a missing number before skipping it.
    Thread.Sleep 3000
    Expect.equal seen.Count 2 "the uncommitted event is not delivered yet"
    transaction.Commit()
    wait (projection.CatchUpAsync())
    Expect.equal seen.Count 3 "the event that committed late is delivered"

let private namedProgress =
    testCase "projection: named progress resumes after a restart, and FromStart reads everything again"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let run (events: int list) (progress: ProjectionProgress) =
            let api =
                Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                    (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("NamedProgress" + suffix)
            try
                let tallies = tallyAggregate api "NamedProgressTally"
                Fcqrs.wireSagaStarters api []
                let seen = Collections.Concurrent.ConcurrentQueue<int>()
                use projection =
                    Fcqrs.projection api
                        (Projection.single progress (fun message ->
                            match message with
                            | :? Event<TallyEvent> as event -> let (Tallied amount) = event.EventDetails in seen.Enqueue amount
                            | _ -> ()))
                for amount in events do
                    tallies.Send (Fcqrs.newCid ()) (Fcqrs.aggregateId "tally") (Tally amount) (fun _ -> true)
                    |> fun work -> Async.RunSynchronously(work, 20000)
                    |> ignore
                wait (projection.CatchUpAsync())
                List.ofSeq seen
            finally
                wait (api.Stop())
        try
            Expect.equal (run [ 1; 2 ] (Named "tallies")) [ 1; 2 ] "the first run handles both events"
            Expect.equal (run [ 3 ] (Named "tallies")) [ 3 ] "a named projection resumes after the events it handled"
            Expect.equal (run [] FromStart) [ 1; 2; 3 ] "FromStart reads the whole journal again"
            Expect.equal (run [] (Named "another")) [ 1; 2; 3 ] "a new name reads the whole journal once"
        finally
            deleteDatabases [ journalPath; projectionPath ]

/// FCQRS names its own projections with `fcqrs-`, such as the schedule dispatcher's
/// `fcqrs-schedule-index`. A user projection with that name would share its stored read positions.
let private reservedPrefix =
    testCase "projection: a name that starts with fcqrs- is refused at registration in F# and C#"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let refused what (register: unit -> unit) =
            let error = Expect.throwsC (fun () -> register ()) id
            match error with
            | :? ArgumentException as error -> Expect.stringContains error.Message "'fcqrs-'" $"{what}: the error names the prefix"
            | other -> failtest $"{what}: expected ArgumentException, got {other.GetType().Name}: {other.Message}"
        let api =
            Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("ReservedPrefix" + suffix)
        try
            let ignoreEvent = fun (_: obj) -> ()
            refused "Fcqrs.projection with Named" (fun () -> ignore (Fcqrs.projection api (Projection.single (Named "fcqrs-schedule-index") ignoreEvent)))
            refused "Fcqrs.transactionalProjection" (fun () ->
                ignore (Fcqrs.transactionalProjection api (TransactionalProjectionOptions("fcqrs-mine", sqliteStore journalPath projectionPath)) (fun _ _ _ -> Task.CompletedTask)))
            refused "QueryApi.Init" (fun () -> ignore (FCQRS.CSharp.QueryApi.Init(api, Action<obj>(ignoreEvent), "fcqrs-mine")))
            let builder () = ServiceCollection().AddFcqrs(sqliteString journalPath, "ReservedPrefixHost" + suffix)
            refused "AddProjection" (fun () -> ignore (builder().AddProjection(Action<obj>(ignoreEvent), "fcqrs-mine")))
            refused "AddProjection with services" (fun () -> ignore (builder().AddProjection(Func<IServiceProvider, Action<obj>>(fun _ -> Action<obj>(ignoreEvent)), "fcqrs-mine")))
            refused "AddTransactionalProjection" (fun () ->
                ignore (builder().AddTransactionalProjection(
                        TransactionalProjectionOptions("fcqrs-mine", sqliteStore journalPath projectionPath),
                        Func<DbConnection, DbTransaction, EventEnvelope, Task>(fun _ _ _ -> Task.CompletedTask))))
            refused "AddKeyedTransactionalProjection" (fun () ->
                ignore (builder().AddKeyedTransactionalProjection(
                        TransactionalProjectionOptions("fcqrs-mine", sqliteStore journalPath projectionPath),
                        Func<DbConnection, DbTransaction, EventEnvelope, Task>(fun _ _ _ -> Task.CompletedTask))))
            // Only the prefix is reserved.
            use allowed = Fcqrs.projection api (Projection.single (Named "my-fcqrs-projection") ignoreEvent)
            wait (allowed.CatchUpAsync())
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]


/// A handler can read rows that other aggregates' events wrote, so a projection applies a pass in
/// the order the journal numbered the events. Grouped by persistence ID, "alpha" would come first.
let private journalOrder =
    testCase "projection: a pass applies events across aggregates in journal order"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let api =
            Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("JournalOrder" + suffix)
        try
            let tallies = tallyAggregate api "JournalOrderTally"
            Fcqrs.wireSagaStarters api []
            // Stored before the projections start, so each one's first pass holds all four.
            for id, amount in [ "zeta", 1; "alpha", 2; "zeta", 3; "alpha", 4 ] do
                tallies.Send (Fcqrs.newCid ()) (Fcqrs.aggregateId id) (Tally amount) (fun _ -> true)
                |> fun work -> Async.RunSynchronously(work, 20000)
                |> ignore
            let amount (message: obj) =
                match message with
                | :? Event<TallyEvent> as event -> let (Tallied amount) = event.EventDetails in Some amount
                | _ -> None
            let record (seen: Collections.Concurrent.ConcurrentQueue<int>) message = amount message |> Option.iter seen.Enqueue
            let fromStart, named, transactional =
                Collections.Concurrent.ConcurrentQueue<int>(),
                Collections.Concurrent.ConcurrentQueue<int>(),
                Collections.Concurrent.ConcurrentQueue<int>()
            use inMemory = Fcqrs.projection api (Projection.single FromStart (record fromStart))
            use stored = Fcqrs.projection api (Projection.single (Named "journal-order") (record named))
            use committed =
                Fcqrs.transactionalProjection api
                    (TransactionalProjectionOptions("JournalOrder", sqliteStore journalPath projectionPath))
                    (fun _ _ envelope -> record transactional envelope.Event; Task.CompletedTask)
            for projection in [ inMemory; stored; committed ] do
                wait (projection.CatchUpAsync())
            Expect.equal (List.ofSeq fromStart) [ 1; 2; 3; 4 ] "a FromStart projection applies the journal order"
            Expect.equal (List.ofSeq named) [ 1; 2; 3; 4 ] "a named projection applies the journal order"
            Expect.equal (List.ofSeq transactional) [ 1; 2; 3; 4 ] "a transactional projection applies the journal order"
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]


let private transientJournalFailure =
    testCase "projection: a journal that cannot be read for a while delays the projection without stopping it"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let api =
            Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("TransientJournal" + suffix)
        try
            let tallies = tallyAggregate api "TransientJournalTally"
            Fcqrs.wireSagaStarters api []
            let seen = Collections.Concurrent.ConcurrentQueue<int>()
            use projection =
                Fcqrs.projection api
                    (Projection.single FromStart (fun message ->
                        match message with
                        | :? Event<TallyEvent> as event -> let (Tallied amount) = event.EventDetails in seen.Enqueue amount
                        | _ -> ()))
            let tally amount =
                tallies.Send (Fcqrs.newCid ()) (Fcqrs.aggregateId "tally") (Tally amount) (fun _ -> true)
                |> fun work -> Async.RunSynchronously(work, 20000)
                |> ignore
            tally 1
            wait (projection.CatchUpAsync())
            let rename (from: string) (target: string) =
                use connection = new SqliteConnection(sqliteString journalPath)
                connection.Open()
                execute connection None $"ALTER TABLE {from} RENAME TO {target}" []
            // The journal cannot be read: background polls and this caller's wait fail.
            rename "journal" "journal_away"
            Expect.throws (fun () -> wait (projection.CatchUpAsync())) "a wait during the outage fails"
            Thread.Sleep 2500
            Expect.isFalse projection.Completion.IsCompleted "the projection keeps running through the outage"
            rename "journal_away" "journal"
            tally 2
            wait (projection.CatchUpAsync())
            Expect.equal (List.ofSeq seen) [ 1; 2 ] "the projection resumes after the outage"
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]


/// A resilient projection retries a pass that fails part-way. The events that pass had applied are
/// not applied again, so their correlation waiters are told when a later pass completes.
let private heldAcrossRetry =
    testCase "projection: a correlation waiter is notified when its pass fails after its event was applied"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let api =
            Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("HeldRetry" + suffix)
        try
            let tallies = tallyAggregate api "HeldRetryTally"
            Fcqrs.wireSagaStarters api []
            let seen = Collections.Concurrent.ConcurrentQueue<int>()
            use projection =
                Fcqrs.projection api
                    (Projection.single (Named "held-retry") (fun message ->
                        match message with
                        | :? Event<TallyEvent> as event -> let (Tallied amount) = event.EventDetails in seen.Enqueue amount
                        | _ -> ()))
            // Creates the progress table.
            wait (projection.CatchUpAsync())
            let journal (sql: string) =
                use connection = new SqliteConnection(sqliteString journalPath)
                connection.Open()
                execute connection None sql []
            // While its trigger exists, the progress of this aggregate cannot be stored.
            let failProgressOf (id: string) =
                journal $"CREATE TRIGGER fail_{id} BEFORE INSERT ON fcqrs_projection_progress WHEN NEW.persistence_id LIKE '%%/{id}' BEGIN SELECT RAISE(ABORT, 'injected failure'); END"
            let allowProgressOf (id: string) = journal $"DROP TRIGGER fail_{id}"
            let tally (id: string) (amount: int) =
                tallies.Send (Fcqrs.newCid ()) (Fcqrs.aggregateId id) (Tally amount) (fun _ -> true)
                |> fun work -> Async.RunSynchronously(work, 20000)
                |> ignore
            let until (what: string) (condition: unit -> bool) =
                let deadline = DateTime.UtcNow.AddSeconds 20.0
                while not (condition ()) && DateTime.UtcNow < deadline do
                    Thread.Sleep 20
                Expect.isTrue (condition ()) what
            // The projection cannot get past the first event, so the two after it share one pass.
            failProgressOf "blocker"
            tally "blocker" 0
            let waiting =
                Fcqrs.sendAwaiting (projection :> FCQRS.Query.ISubscribe<IMessageWithCID>)
                    tallies (Fcqrs.newCid ()) (Fcqrs.aggregateId "first") (Tally 1) (fun _ -> true)
                |> Async.StartAsTask
            until "the waiter's event is journaled" (fun () ->
                sqliteScalar journalPath "SELECT COUNT(*) FROM journal WHERE persistence_id LIKE 'HeldRetryTally/%/first'" = 1L)
            tally "second" 2
            // The next pass applies the waiter's event and fails on the one after it.
            failProgressOf "second"
            allowProgressOf "blocker"
            until "the pass reached the event after the waiter's" (fun () -> seen |> Seq.contains 2)
            // The handler has returned, and storing its progress fails straight after.
            Thread.Sleep 300
            allowProgressOf "second"
            let first = Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds 15.0)).GetAwaiter().GetResult()
            let told = obj.ReferenceEquals(first, waiting) && waiting.Status = TaskStatus.RanToCompletion
            // Observe a timeout the waiter may still raise.
            waiting.ContinueWith(fun (work: Task<Event<TallyEvent>>) -> work.Exception |> ignore) |> ignore
            Expect.isGreaterThanOrEqual (seen |> Seq.filter (fun amount -> amount = 2) |> Seq.length) 2 "the pass that applied the waiter's event failed on the next one"
            Expect.isTrue told "the waiter is told once a later pass completes"
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]


// Most queries read only writes numbered above what was handled a LateWriteWindow ago. A write that
// takes longer than the window to commit is found by the next full scan instead of being skipped.
let private veryLateCommit server =
    use fixture = new Fixture(Some server, snapshotReads = true)
    fixture.Send("template", 1)
    let options = fixture.Options "very-late"
    options.LateWriteWindow <- TimeSpan.FromSeconds 1.0
    options.FullScanInterval <- TimeSpan.FromSeconds 6.0
    use projection = Fcqrs.transactionalProjection fixture.Api options fixture.Apply
    wait (projection.CatchUpAsync())
    // Takes a journal number now and commits after the window, behind later-numbered writes.
    let delayed, transaction = fixture.HoldInsert ""
    use _delayed = delayed
    use transaction = transaction
    fixture.Send("commits-first", 2)
    wait (projection.CatchUpAsync())
    Thread.Sleep 3000
    transaction.Commit()
    let deadline = DateTime.UtcNow.AddSeconds 20.0
    while fixture.Scalar "SELECT COUNT(*) FROM applied_events" < 3L && DateTime.UtcNow < deadline do
        Thread.Sleep 200
    Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM applied_events") 3L "the next full scan handles the write that committed after the window"

// Two aggregate types whose events share a journal. A projection that names one type sees only
// that type's events.
let private filterTallies api =
    tallyAggregate api "FilterKeep", tallyAggregate api "FilterSkip"

let private tallyOn (aggregate: AggregateHandle<TallyCommand, TallyEvent>) (id: string) (amount: int) =
    aggregate.Send (Fcqrs.newCid ()) (Fcqrs.aggregateId id) (Tally amount) (fun _ -> true)
    |> fun work -> Async.RunSynchronously(work, 20000)
    |> ignore

// 20 events of each type, interleaved, over two IDs per type: FilterKeep holds 1..20, FilterSkip
// 101..120. The FilterKeep events alternate between IDs "a" and "b", so grouping by ID would
// reorder them.
let private interleavedFilterEvents keep skip =
    for amount in 1..20 do
        let id = if amount % 2 = 0 then "a" else "b"
        tallyOn keep id amount
        tallyOn skip id (100 + amount)

let private tallied (message: obj) =
    match message with
    | :? Event<TallyEvent> as event -> let (Tallied amount) = event.EventDetails in Some amount
    | _ -> None

let private envelopesRead (projection: IProjection) =
    (projection :?> IJournalReadCount).EnvelopesRead

let private entityFilterReadsOnlyItsTypes =
    testCase "projection: an entity filter reads only its types"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let api =
            Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("EntityFilter" + suffix)
        try
            let keep, skip = filterTallies api
            Fcqrs.wireSagaStarters api []
            interleavedFilterEvents keep skip
            let seen = Collections.Concurrent.ConcurrentQueue<int>()
            use projection =
                Fcqrs.projection api
                    (Projection.single FromStart (fun message -> tallied message |> Option.iter seen.Enqueue)
                     |> Projection.ofEntities [ "FilterKeep" ])
            wait (projection.CatchUpAsync())
            Expect.equal (List.ofSeq seen) [ 1..20 ] "the projection sees every FilterKeep event in journal order and no FilterSkip event"
            Expect.equal (envelopesRead projection) 20L "the projection read no FilterSkip event"
            tallyOn skip "a" 121
            tallyOn keep "a" 21
            wait (projection.CatchUpAsync())
            Expect.equal (List.ofSeq seen) [ 1..21 ] "a later pass reads only FilterKeep events too"
            Expect.equal (envelopesRead projection) 21L "a later pass read no FilterSkip event"
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]

let private entityFilterTransactional server =
    use fixture = new Fixture(server)
    let keep, skip = filterTallies fixture.Api
    interleavedFilterEvents keep skip
    let options = fixture.Options "entity-filter"
    options.Entities <- [ "FilterKeep" ]
    let seen = Collections.Concurrent.ConcurrentQueue<string * int64 * int>()
    use projection =
        Fcqrs.transactionalProjection fixture.Api options (fun _ _ envelope ->
            tallied envelope.Event |> Option.iter (fun amount -> seen.Enqueue(envelope.PersistenceId, envelope.SequenceNr, amount))
            Task.CompletedTask)
    wait (projection.CatchUpAsync())
    let seen = List.ofSeq seen
    Expect.equal (seen |> List.map (fun (_, _, amount) -> amount)) [ 1..20 ] "the projection applies every FilterKeep event in journal order and no FilterSkip event"
    for persistenceId, events in seen |> List.groupBy (fun (persistenceId, _, _) -> persistenceId) do
        Expect.isTrue (persistenceId.StartsWith("FilterKeep/", StringComparison.Ordinal)) "only FilterKeep IDs are applied"
        Expect.equal (events |> List.map (fun (_, sequenceNr, _) -> sequenceNr)) [ 1L..10L ] "each ID's events arrive in sequence order"
    Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM fcqrs_projection_progress WHERE projection_name = 'entity-filter'") 2L
        "progress is stored for the two FilterKeep IDs"
    Expect.equal (fixture.Scalar "SELECT COUNT(*) FROM fcqrs_projection_progress WHERE projection_name = 'entity-filter' AND persistence_id NOT LIKE 'FilterKeep/%'") 0L
        "no progress is stored for another type"

let private entityFilterSkipsOtherRowsInSql =
    testCase "projection: an entity filter keeps other types' rows in the database"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let api =
            Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("EntitySql" + suffix)
        try
            let keep, skip = filterTallies api
            let other = tallyAggregate api "FilterOther"
            Fcqrs.wireSagaStarters api []
            // FilterKeep events before and after the FilterSkip rows, so a listing without the
            // filter would read FilterSkip rows between them.
            for amount in 1..5 do tallyOn keep "keep" amount
            [ for worker in 1..20 ->
                async {
                    for amount in 1..100 do
                        do! skip.Send (Fcqrs.newCid ()) (Fcqrs.aggregateId $"skip-{worker}") (Tally amount) (fun _ -> true) |> Async.Ignore
                } ]
            |> Async.Parallel
            |> fun work -> Async.RunSynchronously(work, 120000)
            |> ignore
            for amount in 6..10 do tallyOn keep "keep" amount
            for amount in 1..20 do tallyOn other "other" amount
            let count (projection: Projection) =
                let seen = ref 0
                use started =
                    Fcqrs.projection api
                        { projection with Handle = fun message -> (if (tallied message).IsSome then Interlocked.Increment(&seen.contents) |> ignore); [] }
                wait (started.CatchUpAsync())
                seen.Value, envelopesRead started, (started :?> IJournalReadCount).RowsListed
            let filtered entities = Projection.single FromStart ignore |> Projection.ofEntities entities
            Expect.equal (count (filtered [ "FilterKeep" ])) (10, 10L, 10L) "a filtered projection reads and lists only the 10 FilterKeep events"
            Expect.equal (count (filtered [ "FilterKeep"; "FilterOther" ])) (30, 30L, 30L) "two names read both types"
            Expect.equal (count (filtered [ "FilterKee_" ])) (0, 0L, 0L) "an underscore in a name is not a LIKE wildcard"
            Expect.equal (count (filtered [ "Filter" ])) (0, 0L, 0L) "a name selects whole entity names, not prefixes of them"
            let all, read, _ = count (Projection.single FromStart ignore)
            Expect.equal all 2030 "an unfiltered projection in the same journal still sees every event"
            Expect.isGreaterThanOrEqual read 2030L "an unfiltered projection reads every event"
            let seen = ref 0
            use fromCSharp =
                FCQRS.CSharp.QueryApi.Init(api, Action<obj>(fun message -> if (tallied message).IsSome then Interlocked.Increment(&seen.contents) |> ignore), null, [ "FilterKeep" ])
            wait (fromCSharp.CatchUpAsync())
            Expect.equal seen.Value 10 "QueryApi.Init takes the same entity filter"
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]

// Akka names a sharding region Uri.EscapeDataString(name), and the persistence ID starts with the
// region's name. A projection names the entity as it was registered.
let private entityFilterEscapedNames =
    testCase "projection: an entity filter takes a registered name that persistence IDs escape"
    <| fun _ ->
        let suffix, journalPath, projectionPath = sqlitePaths ()
        let api =
            Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
                (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) ("EntityEscaped" + suffix)
        try
            let order, orderLine, siparis =
                tallyAggregate api "Order", tallyAggregate api "Order Line", tallyAggregate api "Sipariş"
            Fcqrs.wireSagaStarters api []
            for amount in 1..4 do tallyOn order "o" amount
            for amount in 1..2 do tallyOn orderLine "l" (10 + amount)
            for amount in 1..3 do tallyOn siparis "s" (20 + amount)
            let prefixes =
                use connection = new SqliteConnection(sqliteString journalPath)
                connection.Open()
                use command = connection.CreateCommand()
                command.CommandText <- "SELECT DISTINCT substr(persistence_id, 1, instr(persistence_id, '/') - 1) FROM journal ORDER BY 1"
                use reader = command.ExecuteReader()
                [ while reader.Read() do reader.GetString 0 ]
            Expect.equal prefixes [ "Order"; "Order%20Line"; "Sipari%C5%9F" ] "persistence IDs start with the escaped names"
            let seen (entities: string list) =
                let amounts = Collections.Concurrent.ConcurrentQueue<int>()
                use projection =
                    Fcqrs.projection api
                        (Projection.single FromStart (fun message -> tallied message |> Option.iter amounts.Enqueue)
                         |> Projection.ofEntities entities)
                wait (projection.CatchUpAsync())
                List.ofSeq amounts
            Expect.equal (seen [ "Sipariş" ]) [ 21; 22; 23 ] "a non-ASCII name selects its events"
            Expect.equal (seen [ "Order Line" ]) [ 11; 12 ] "a name with a space selects its events"
            Expect.equal (seen [ "Order" ]) [ 1; 2; 3; 4 ] "Order does not select Order Line"
            let options = TransactionalProjectionOptions("escaped", sqliteStore journalPath projectionPath)
            options.Entities <- [ "Sipariş" ]
            let applied = Collections.Concurrent.ConcurrentQueue<int>()
            use transactional =
                Fcqrs.transactionalProjection api options (fun _ _ envelope ->
                    tallied envelope.Event |> Option.iter applied.Enqueue
                    Task.CompletedTask)
            wait (transactional.CatchUpAsync())
            Expect.equal (List.ofSeq applied) [ 21; 22; 23 ] "a transactional projection takes the registered name too"
        finally
            wait (api.Stop())
            deleteDatabases [ journalPath; projectionPath ]

// Runs `check` with a store over a journal that Akka created with its own schema and indexes and
// that holds the filter tests' interleaved events. Its second argument returns the EXPLAIN QUERY
// PLAN of a command the store builds on an open journal connection.
let private withSqlitePlans (name: string) (check: SqlProjectionStore -> ((DbConnection -> DbCommand) -> string) -> unit) =
    let suffix, journalPath, projectionPath = sqlitePaths ()
    let api =
        Fcqrs.actor (VerifySerialization.configuration().Build()) NullLoggerFactory.Instance
            (Some(Fcqrs.connect FCQRS.Actor.DBType.Sqlite (sqliteString journalPath))) (name + suffix)
    try
        let keep, skip = filterTallies api
        Fcqrs.wireSagaStarters api []
        interleavedFilterEvents keep skip
        let store = sqliteStore journalPath projectionPath
        use connection = new SqliteConnection(sqliteString journalPath)
        connection.Open()
        let plan (build: DbConnection -> DbCommand) =
            use command = build connection
            command.CommandText <- "EXPLAIN QUERY PLAN " + command.CommandText
            use reader = command.ExecuteReader()
            [ while reader.Read() do reader.GetString 3 ] |> String.concat " | "
        check store plan
    finally
        wait (api.Stop())
        deleteDatabases [ journalPath; projectionPath ]

let private sqliteByNumber = "USING INTEGER PRIMARY KEY (rowid>?)"

// The listing and the incremental capture are bounded by the journal number, so they must read by
// it. Reading the persistence-ID index's range instead reads, and for the listing sorts, the
// entity's whole history on every call, which makes a first pass quadratic in that history.
let private entityFilterSqlitePlans =
    testCase "projection: an entity filter's SQLite listing and incremental capture read by journal number"
    <| fun _ ->
        withSqlitePlans "EntityPlans" (fun store plan ->
            let entities = validateEntities "entities" [ "FilterKeep" ]
            let listing = plan (fun connection -> store.ListCommand(connection, 0L, 500L, entities))
            Expect.stringContains listing sqliteByNumber "the listing reads the rows above its journal number"
            Expect.isFalse (listing.Contains "journal_uq") $"the listing does not read the persistence-ID index: {listing}"
            Expect.isFalse (listing.Contains "TEMP B-TREE") $"the listing does not sort: {listing}"
            let since = plan (fun connection -> store.CaptureSinceCommand(connection, 0L, entities))
            Expect.stringContains since sqliteByNumber "the incremental capture reads the rows above its journal number"
            Expect.isFalse (since.Contains "journal_uq") $"the incremental capture does not read the persistence-ID index: {since}"
            let all = plan (fun connection -> store.CaptureAllCommand(connection, entities))
            Expect.stringContains all "journal_uq (persistence_id>? AND persistence_id<?)" "the full scan reads only the entity's range of the index")

// An unfiltered projection's incremental capture is bounded by the journal number too. Reading the
// persistence-ID index instead walks every row of the journal on each poll, so a poll's cost grows
// with the journal rather than with the writes since the last one.
let private unfilteredSqlitePlans =
    testCase "projection: an unfiltered SQLite incremental capture reads by journal number"
    <| fun _ ->
        withSqlitePlans "UnfilteredPlans" (fun store plan ->
            let since = plan (fun connection -> store.CaptureSinceCommand(connection, 0L, []))
            Expect.stringContains since sqliteByNumber "the incremental capture reads the rows above its journal number"
            Expect.isFalse (since.Contains "journal_uq") $"the incremental capture does not read the persistence-ID index: {since}")

// The same choice on SQL Server, whose planner seeks the persistence-ID index from a LIKE prefix
// when it estimates that cheaper, and keeps a cached plan for later values. The queries bounded by
// the journal number read Akka's clustered index on it, PK_journal; the full scan seeks the
// entity's range of the persistence-ID index, UQ_journal, which a binary collation orders by code.
let private sqlServerPlans server =
    use fixture = new Fixture(Some server)
    let keep, skip = filterTallies fixture.Api
    interleavedFilterEvents keep skip
    let entities = validateEntities "entities" [ "FilterKeep" ]
    // The actual plan, which SQL Server returns as a result set after the query's own.
    let plan (command: Data.Common.DbConnection -> Data.Common.DbCommand) =
        use connection = fixture.OpenJournal()
        execute connection None "SET STATISTICS XML ON" []
        use command = command connection
        use reader = command.ExecuteReader()
        let mutable xml = ""
        let mutable reading = true
        while reading do
            while reader.Read() do
                if reader.FieldCount = 1 && reader.GetName 0 = "Microsoft SQL Server 2005 XML Showplan" then
                    xml <- reader.GetString 0
            reading <- reader.NextResult()
        Expect.isNotEmpty xml "SQL Server returned the plan"
        xml
    let byNumber (what: string) (xml: string) =
        Expect.stringContains xml "Index=\"[PK_journal]\"" $"{what} reads the clustered index on the journal number"
        Expect.isFalse (xml.Contains "Index=\"[UQ_journal]\"") $"{what} does not read the persistence-ID index"
    byNumber "the listing" (plan (fun connection -> fixture.Store.ListCommand(connection, 0L, 500L, entities)))
    byNumber "the incremental capture" (plan (fun connection -> fixture.Store.CaptureSinceCommand(connection, 0L, entities)))
    byNumber "the unfiltered incremental capture" (plan (fun connection -> fixture.Store.CaptureSinceCommand(connection, 0L, [])))
    let all = plan (fun connection -> fixture.Store.CaptureAllCommand(connection, entities))
    Expect.stringContains all "Index=\"[UQ_journal]\"" "the full scan reads the persistence-ID index"
    Expect.stringContains all "<SeekPredicates>" "the full scan seeks the entity's range of it"

// The same choice on Oracle, held by a hint: the queries bounded by the journal number read the
// index on it, PK_journal, and not the persistence-ID index, UQ_journal.
let private oraclePlans server =
    use fixture = new Fixture(Some server)
    let keep, skip = filterTallies fixture.Api
    interleavedFilterEvents keep skip
    let entities = validateEntities "entities" [ "FilterKeep" ]
    // The objects EXPLAIN PLAN says the query reads, with the parameters it has.
    let plan (command: Data.Common.DbConnection -> Data.Common.DbCommand) =
        use connection = fixture.OpenJournal()
        use command = command connection
        let statement = Guid.NewGuid().ToString("N").Substring(0, 30)
        command.CommandText <- $"EXPLAIN PLAN SET STATEMENT_ID = '{statement}' FOR {command.CommandText}"
        command.ExecuteNonQuery() |> ignore
        use read = TestDatabases.command connection None "SELECT operation || ' ' || options || ' ' || object_name FROM PLAN_TABLE WHERE statement_id = @statement ORDER BY id" [ "@statement", box statement ]
        use reader = read.ExecuteReader()
        let steps = [ while reader.Read() do reader.GetString 0 ]
        Expect.isNonEmpty steps "Oracle returned the plan"
        String.concat "; " steps
    let byNumber (what: string) (steps: string) =
        Expect.stringContains steps "PK_journal" $"{what} reads the index on the journal number: {steps}"
        Expect.isFalse (steps.Contains "UQ_journal") $"{what} does not read the persistence-ID index: {steps}"
    byNumber "the listing" (plan (fun connection -> fixture.Store.ListCommand(connection, 0L, 500L, entities)))
    byNumber "the incremental capture" (plan (fun connection -> fixture.Store.CaptureSinceCommand(connection, 0L, entities)))
    byNumber "the unfiltered incremental capture" (plan (fun connection -> fixture.Store.CaptureSinceCommand(connection, 0L, [])))

// A FilterKeep event that takes its journal number before later-numbered events and commits after
// them reaches a filtered projection in a later pass.
let private entityFilterLateCommit server =
    use fixture = new Fixture(Some server, snapshotReads = true)
    let keep, skip = filterTallies fixture.Api
    let seen = Collections.Concurrent.ConcurrentQueue<int>()
    use projection =
        Fcqrs.projection fixture.Api
            (Projection.single FromStart (fun message -> tallied message |> Option.iter seen.Enqueue)
             |> Projection.ofEntities [ "FilterKeep" ])
    tallyOn keep "template" 1
    wait (projection.CatchUpAsync())
    // Takes a journal number and holds its commit while later-numbered events commit.
    let delayed, transaction = fixture.HoldInsert "persistence_id LIKE 'FilterKeep/%'"
    use _delayed = delayed
    use transaction = transaction
    tallyOn skip "skip" 101
    tallyOn keep "commits-first" 2
    wait (projection.CatchUpAsync())
    Thread.Sleep 3000
    Expect.equal (List.ofSeq seen) [ 1; 2 ] "the uncommitted event is not delivered yet"
    transaction.Commit()
    wait (projection.CatchUpAsync())
    Expect.equal (List.ofSeq seen) [ 1; 2; 1 ] "the FilterKeep event that committed late is delivered"
    Expect.equal (envelopesRead projection) 3L "the projection read no FilterSkip event"

let tests =
    testSequenced (
        testList "transactional projection catch-up"
            [ testCase "SQLite: catch-up spans all aggregate histories" (fun _ -> allAggregates None)
              rollbackAndRecovery
              ownedRetries
              cancellationAndDispose
              deletedHistory
              fixedBoundary
              wrongJournalSource
              timeoutIsolation
              actorShutdown
              hostedProjectionInjection
              keyedProjection
              shardingBookkeeping
              coordinatorBookkeeping
              causalNotification
              heldWaiterOrder
              observedTimeout
              nullCorrelationId
              namedProgress
              reservedPrefix
              journalOrder
              transientJournalFailure
              heldAcrossRetry
              testCase "SQLite: competing projection instances do not double-apply" (fun _ -> concurrentInstances None)
              entityFilterReadsOnlyItsTypes
              testCase "SQLite: a transactional projection with an entity filter applies and stores only its types" (fun _ -> entityFilterTransactional None)
              entityFilterSkipsOtherRowsInSql
              entityFilterEscapedNames
              entityFilterSqlitePlans
              unfilteredSqlitePlans
              for server, variable in [ TestDatabases.postgres, "FCQRS_TEST_POSTGRES"; TestDatabases.sqlServer, "FCQRS_TEST_SQLSERVER"; TestDatabases.oracle, "FCQRS_TEST_ORACLE" ] do
                  match server with
                  | Some server ->
                      let name = server.Kind.Name
                      testCase $"{name}: a transactional projection with an entity filter applies and stores only its types" (fun _ -> entityFilterTransactional (Some server))
                      testCase $"{name}: an entity filter receives its event that commits after later-numbered ones" (fun _ -> entityFilterLateCommit server)
                      testCase $"{name}: catch-up spans all aggregate histories" (fun _ -> allAggregates (Some server))
                      testCase $"{name}: competing projection instances do not double-apply" (fun _ -> concurrentInstances (Some server))
                      testCase $"{name}: a late commit below the previous global offset is processed" (fun _ -> commitInversion server)
                      testCase $"{name}: catch-up sees a lower journal number committed during startup" (fun _ -> commitDuringStartup server)
                      testCase $"{name}: a projection receives an event that commits after later-numbered ones" (fun _ -> lateCommitProjection server)
                      testCase $"{name}: a write that commits after the late-write window is handled by the next full scan" (fun _ -> veryLateCommit server)
                      if server.Kind = TestDatabases.SqlServer then
                          testCase "SQL Server: the journal-number queries read by journal number, and the full scan reads the entity's range" (fun _ -> sqlServerPlans server)
                      if server.Kind = TestDatabases.Oracle then
                          testCase "Oracle: the journal-number queries read by journal number" (fun _ -> oraclePlans server)
                      if server.Kind = TestDatabases.PostgreSql then
                          testCase "PostgreSQL: an older ambient snapshot cannot weaken catch-up" (fun _ -> postgresAmbientSnapshot server)
                  | None ->
                      ptestCase $"{variable}: set it to run the integration tests on that server" ignore ])
