namespace Lem.Ledger.Host

open System.Threading
open System.Threading.Tasks
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Sdk
open Lem.Ledger

/// The host's working store of the decision ledger (spec §12.5): one stream per decision on the host's
/// event store (`ledger/<store>/<decision-id>`, stored events in a linear chain), the index stream
/// (`ledger/<store>/index`: one entry per opening, status change or promotion, keyed by its event) and
/// the in-memory projection rebuilt from them at start (`LedgerIndex`). Decision actors append to the
/// decision streams; `WorkingStore.refresh` then brings the projection and the index up to date. Use the
/// functions of `WorkingStore`.
[<Sealed>]
type WorkingStore internal (id: string, log: EventLog<StoredEvent>, index: EventLog<IndexEntry>) =
    let gate = obj ()
    let mutable projection = LedgerIndex.empty

    /// Names the store: its streams are `ledger/<id>/…`.
    member _.Id = id
    /// The decision streams' log.
    member _.Log = log
    /// The index stream's log.
    member _.Index = index

    /// The projection now.
    member _.Projection: Projection = lock gate (fun () -> projection)

    member internal _.Update(change: Projection -> Projection) =
        lock gate (fun () -> projection <- change projection)

    override _.ToString() = "WorkingStore(" + id + ")"

[<RequireQualifiedAccess>]
module WorkingStore =
    /// What the store's own appends (the index, `LedgerStore.Append`) are attributed to.
    [<Literal>]
    let Via = "ledger-store"

    let private readAll (log: EventLog<'E>) (stream: StreamId) (cancellation: CancellationToken) =
        task {
            let pages = ResizeArray<Recorded<'E>>()
            let mutable reading = true

            while reading do
                let! page = log.Read stream (int64 pages.Count) EventLog.PageSize cancellation

                if page.IsEmpty then
                    reading <- false
                else
                    pages.AddRange page

            return List.ofSeq pages
        }

    /// Appends an index entry once: keyed by the event it records, so appending it again changes nothing.
    let private addEntry
        (store: WorkingStore)
        (recorded: Recorded<StoredEvent>)
        (entry: IndexEntry)
        (cancellation: CancellationToken)
        =
        task {
            let stream = LedgerIndex.stream store.Id

            let meta =
                {
                    At = Instant.ofUnixMicroseconds recorded.Event.At
                    By = Attribution.create recorded.Event.By Via
                    Key = LedgerIndex.key recorded.Ref
                    Cause = Some recorded.Ref
                }

            let mutable added = false

            while not added do
                let! head = store.Index.Head stream cancellation

                match! store.Index.Append stream head meta [ entry ] cancellation with
                | Ok _
                | Error(Duplicate _) -> added <- true
                | Error(Conflict _) -> ()
        }

    /// Reads a decision's stream, puts its state into the projection, and indexes its events after
    /// `after` that open it, change its status or promote it. Returns its state.
    let refreshTask
        (store: WorkingStore)
        (decision: DecisionId)
        (after: int64)
        (cancellation: CancellationToken)
        : Task<DecisionState> =
        task {
            let! events = readAll store.Log (LedgerMachine.stream store.Id decision) cancellation
            let entries = ResizeArray<Recorded<StoredEvent> * IndexEntry>()
            let mutable state = Decision.initial

            for recorded in events do
                state <- Decision.evolve state recorded.Event

                match LedgerIndex.change recorded.Event.Event, state.Decision with
                | Some change, Some record when recorded.Seq > after ->
                    entries.Add(
                        recorded,
                        {
                            Decision = decision
                            Seq = recorded.Seq
                            Change = change
                            Scope = record.Scope
                            Status = record.Status
                        }
                    )
                | _ -> ()

            match state.Decision with
            | Some record -> store.Update(LedgerIndex.upsert (LedgerIndex.entryOf record state.Seq))
            | None -> ()

            // The projection first: a watcher the index wakes finds the decision in it.
            for recorded, entry in entries do
                do! addEntry store recorded entry cancellation

            return state
        }

    /// `refreshTask` as an effect.
    let refresh<'R when 'R :> IScope>
        (store: WorkingStore)
        (decision: DecisionId)
        (after: int64)
        : Eff<'R, DecisionState> =
        fun env -> refreshTask store decision after env.Scope.Cancellation

    /// A working store on the host's event store, its projection rebuilt from the index stream and the
    /// decisions' streams.
    let start<'R when 'R :> IScope> (id: string) (log: EventLog<Payload>) : Eff<'R, WorkingStore> =
        fun env ->
            task {
                let cancellation = env.Scope.Cancellation

                let store =
                    WorkingStore(id, EventLog.typed LedgerMachine.schema log, EventLog.typed LedgerIndex.schema log)

                let! entries = readAll store.Index (LedgerIndex.stream id) cancellation

                let decisions =
                    entries |> List.map (fun recorded -> recorded.Event.Decision) |> List.distinct

                for decision in decisions do
                    let! _ = refreshTask store decision System.Int64.MaxValue cancellation
                    ()

                return store
            }

    /// The decisions a query selects now, in id order.
    let private selected (store: WorkingStore) (query: ScopeQuery) : DecisionId list =
        store.Projection.Decisions
        |> Map.toList
        |> List.filter (fun (id, entry) -> ScopeQuery.selects query id entry.Record.Scope)
        |> List.map fst

    let private read
        (store: WorkingStore)
        (query: ScopeQuery)
        (cursor: LedgerCursor)
        (max: int)
        (cancellation: CancellationToken)
        : Task<LedgerPage> =
        task {
            let notices = ResizeArray<LedgerNotice>()
            let mutable position = cursor

            for decision in selected store query do
                let left = max - notices.Count

                if left > 0 then
                    let stream = LedgerMachine.stream store.Id decision

                    let! page =
                        store.Log.Read stream (LedgerCursor.position decision position) left cancellation

                    for recorded in page do
                        notices.Add
                            {
                                Seq = recorded.Seq
                                Event = recorded.Event
                            }

                        position <- LedgerCursor.advance decision recorded.Seq position

            return
                {
                    Events = List.ofSeq notices
                    Cursor = position
                }
        }

    /// Completes when one of the streams is past its position (the others' waits are cancelled).
    let private waitAny
        (store: WorkingStore)
        (waits: (StreamId * int64) list)
        (cancellation: CancellationToken)
        : Task<unit> =
        task {
            use linked = CancellationTokenSource.CreateLinkedTokenSource cancellation

            let pending =
                waits
                |> List.map (fun (stream, after) -> store.Log.WaitPast stream after linked.Token :> Task)

            let! _ = Task.WhenAny pending
            linked.Cancel()
            cancellation.ThrowIfCancellationRequested()
        }

    let private watch
        (store: WorkingStore)
        (query: ScopeQuery)
        (cursor: LedgerCursor)
        (max: int)
        (cancellation: CancellationToken)
        : Task<LedgerPage> =
        task {
            let index = LedgerIndex.stream store.Id
            let mutable result = None

            while result.IsNone do
                // The index head before reading: a decision that opens or is promoted meanwhile moves it.
                let! seen = store.Index.Head index cancellation
                let! page = read store query cursor max cancellation

                if page.Events.IsEmpty then
                    let waits =
                        (index, seen)
                        :: (selected store query
                            |> List.map (fun decision ->
                                LedgerMachine.stream store.Id decision, LedgerCursor.position decision cursor))

                    do! waitAny store waits cancellation
                else
                    result <- Some page

            return result.Value
        }

    let private validate (events: StoredEvent list) : Result<DecisionId, string> =
        match events with
        | [] -> Error "no events"
        | first :: _ ->
            let linked =
                events
                |> List.pairwise
                |> List.forall (fun (before, after) -> after.Parents = [ before.Hash ])

            match events |> List.tryFind (fun e -> e.Decision <> first.Decision) with
            | Some other -> Error("events of " + first.Decision.Value + " and " + other.Decision.Value)
            | None ->
                match events |> List.tryFind (fun e -> e.SchemaVersion > Codecs.SchemaVersion) with
                | Some e -> Error("schema version " + string e.SchemaVersion + " of " + e.Hash.Value)
                | None ->
                    match events |> List.tryFind (Hash.verify >> not) with
                    | Some e -> Error(e.Hash.Value + " is not the hash of its event")
                    | None when not linked -> Error "each event's parents are the event before it"
                    | None -> Ok first.Decision

    let private append
        (store: WorkingStore)
        (events: StoredEvent list)
        (cancellation: CancellationToken)
        : Task<Result<EventHash list, LedgerAppendError>> =
        task {
            match validate events with
            | Error reason -> return Error(LedgerAppendError.Invalid reason)
            | Ok decision ->
                let stream = LedgerMachine.stream store.Id decision
                let hashes = events |> List.map _.Hash
                let mutable result = None

                while result.IsNone do
                    let! existing = readAll store.Log stream cancellation
                    let known = existing |> List.map _.Event.Hash |> Set.ofList
                    let head = existing |> List.tryLast |> Option.map _.Event.Hash
                    let fresh = events |> List.skipWhile (fun e -> known.Contains e.Hash)

                    match fresh with
                    | [] -> result <- Some(Ok hashes)
                    | _ when fresh |> List.exists (fun e -> known.Contains e.Hash) ->
                        result <- Some(Error(LedgerAppendError.Invalid "a known event follows a new one"))
                    | first :: _ when first.Parents <> Option.toList head ->
                        result <- Some(Error(LedgerAppendError.Conflict(decision, head)))
                    | first :: _ ->
                        let last = List.last fresh
                        let after = int64 existing.Length

                        let meta =
                            {
                                At = Instant.ofUnixMicroseconds last.At
                                By = Attribution.create first.By Via
                                Key = IdempotencyKey("append/" + first.Hash.Value)
                                Cause = None
                            }

                        match! store.Log.Append stream after meta fresh cancellation with
                        | Ok _
                        | Error(Duplicate _) ->
                            let! _ = refreshTask store decision after cancellation
                            result <- Some(Ok hashes)
                        | Error(Conflict _) -> ()

                return result.Value
        }

    /// The store as a `LedgerStore` (spec §12.5): appends stored events byte for byte (by hash), reads
    /// and watches the decisions a `ScopeQuery` selects (by their current scope, from the projection).
    let ledgerStore (store: WorkingStore) : LedgerStore =
        {
            Id = store.Id
            Append = append store
            Read = read store
            Watch = watch store
        }
