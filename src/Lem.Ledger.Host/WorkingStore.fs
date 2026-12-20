namespace Lem.Ledger.Host

open System.Threading
open System.Threading.Tasks
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Sdk
open Lem.Ledger

/// One entry of a store's git-anchors stream (`ledger/<store>/git-anchors`, T302h): a workspace's code spans
/// were followed from the commit `From` to `To` (its HEAD then), the baseline its next following starts
/// from; without `From`, HEAD was recorded and nothing followed (the workspace's first baseline). Keyed
/// `git/<workspace>/<from>..<to>` (`GitAnchored.key`). Kept forever: add fields as optional, never change an
/// old entry's JSON without a new schema version (golden: tests/Lem.Ledger.Host.Tests/golden/git-anchors-v1.jsonl).
type GitAnchored =
    {
        /// The workspace: sha256 of its absolute path (`sha256:<hex>`).
        Workspace: string
        /// The commit followed from, if any.
        From: string option
        /// The commit followed to: the workspace's HEAD then.
        To: string
    }

    override this.ToString() =
        match this.From with
        | Some from -> this.Workspace + " " + from + ".." + this.To
        | None -> this.Workspace + " " + this.To

/// The git-anchors stream's entries (T302h).
[<RequireQualifiedAccess>]
module GitAnchored =
    /// The git-anchors stream of a store: `ledger/<store>/git-anchors`.
    let stream (store: string) : StreamId =
        StreamId("ledger/" + store + "/git-anchors")

    /// The cause of following a transition: `git/<from>..<to>`, and `/<n>` when the workspace made the same
    /// transition `n` times before (a branch switched away from and back to), so its commands are new.
    let cause (from: string) (head: string) (times: int) : string =
        let transition = "git/" + from + ".." + head

        if times = 0 then
            transition
        else
            transition + "/" + string times

    /// An entry's key: `git/<workspace>/<to>` for a first baseline (with `/<n>` when the workspace took `<to>` as
    /// a first baseline `n` times before), else `git/<workspace>/<cause>`'s transition (`<from>..<to>`, with
    /// `/<n>` as `cause` has it).
    let key (entry: GitAnchored) (times: int) : IdempotencyKey =
        match entry.From with
        | None when times = 0 -> IdempotencyKey("git/" + entry.Workspace + "/" + entry.To)
        | None -> IdempotencyKey("git/" + entry.Workspace + "/" + entry.To + "/" + string times)
        | Some from -> IdempotencyKey("git/" + entry.Workspace + "/" + (cause from entry.To times).Substring 4)

    /// `{"workspace", "to"}`, and `"from"` when set.
    let entry: Codec<GitAnchored> =
        Codec.record {
            let! workspace =
                Codec.field "workspace" (fun (e: GitAnchored) -> e.Workspace) Codec.string

            and! from = Codec.optionalField "from" (fun e -> e.From) Codec.string
            and! head = Codec.field "to" (fun e -> e.To) Codec.string

            return
                {
                    Workspace = workspace
                    From = from
                    To = head
                }
        }

    /// Version 1 of the git-anchors stream's schema.
    let schema: EventSchema<GitAnchored> = EventSchema.create entry

/// The host's working store of the decision ledger (spec §12.5): one stream per decision on the host's
/// event store (`ledger/<store>/<decision-id>`, stored events in a linear chain), the index stream
/// (`ledger/<store>/index`: one entry per opening, status change or promotion, keyed by its event) and
/// the in-memory projection rebuilt from them at start (`LedgerIndex`). Decision actors are the only
/// writers of the decision streams (`LedgerService`, which also serves the `LedgerStore` contract over
/// this store); `WorkingStore.refresh` then brings the projection and the index up to date, an opening's
/// entry is written before the opening (`indexOpening`), and `start` re-adds the entries a host lost
/// between an append and its refresh. Use the functions of `WorkingStore`.
[<Sealed>]
type WorkingStore
    internal (id: string, log: EventLog<StoredEvent>, index: EventLog<IndexEntry>, anchors: EventLog<GitAnchored>) =
    let gate = obj ()
    let mutable projection = LedgerIndex.empty
    let mutable inGit: Map<DecisionId, Set<EventHash>> = Map.empty
    let mutable baselines: Map<string, string> = Map.empty
    let mutable transitions: Map<string * string * string, int> = Map.empty

    let mutable changed =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    /// Names the store: its streams are `ledger/<id>/…`.
    member _.Id = id
    /// The decision streams' log.
    member _.Log = log
    /// The index stream's log.
    member _.Index = index
    /// The git-anchors stream's log (T302h).
    member _.GitAnchors = anchors

    /// The projection now.
    member _.Projection: Projection = lock gate (fun () -> projection)

    /// Completes when the projection next changes (a decision opens, changes or moves scope): what a
    /// watcher waits on to find decisions that come into its scope.
    member _.Changed: Task = lock gate (fun () -> changed.Task :> Task)

    /// The events of each decision that were ever in the git store (`IndexChange.InGit` entries, T302e).
    member _.InGit: Map<DecisionId, Set<EventHash>> = lock gate (fun () -> inGit)

    /// The commit a workspace's code spans were last followed to (`GitAnchored`, T302h), if any.
    member _.Baseline(workspace: string) : string option =
        lock gate (fun () -> baselines |> Map.tryFind workspace)

    /// How many times a workspace followed its code spans from one commit to another (`from` "": how many times
    /// it took `head` as a first baseline).
    member _.Transitions(workspace: string, from: string, head: string) : int =
        lock gate (fun () -> transitions |> Map.tryFind (workspace, from, head) |> Option.defaultValue 0)

    member internal _.MarkAnchored(entry: GitAnchored) =
        lock gate (fun () ->
            baselines <- baselines |> Map.add entry.Workspace entry.To

            // A first baseline counts as the transition from "" (no commit id is empty).
            let at = entry.Workspace, Option.defaultValue "" entry.From, entry.To

            transitions <-
                transitions
                |> Map.add at (1 + (transitions |> Map.tryFind at |> Option.defaultValue 0)))

    member internal _.MarkInGit(decision: DecisionId, hash: EventHash) =
        lock gate (fun () ->
            let known = inGit |> Map.tryFind decision |> Option.defaultValue Set.empty
            inGit <- inGit |> Map.add decision (known.Add hash))

    member internal _.Update(change: Projection -> Projection) =
        let previous =
            lock gate (fun () ->
                projection <- change projection
                let previous = changed
                changed <- TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                previous)

        previous.TrySetResult() |> ignore

    override _.ToString() = "WorkingStore(" + id + ")"

[<RequireQualifiedAccess>]
module WorkingStore =
    /// What the store's own appends (the index, imports through `LedgerStore.Append`) are attributed via.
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

    /// Appends an index entry once: keyed by the event it records (`key`), so appending it again changes nothing.
    let private addEntry
        (store: WorkingStore)
        (event: EventRef)
        (key: IdempotencyKey)
        (at: int64)
        (by: string)
        (entry: IndexEntry)
        (cancellation: CancellationToken)
        =
        task {
            let stream = LedgerIndex.stream store.Id

            let meta =
                {
                    At = Instant.ofUnixMicroseconds at
                    By = Attribution.create by Via
                    Key = key
                    Cause = Some event
                }

            let mutable added = false

            while not added do
                let! head = store.Index.Head stream cancellation

                match! store.Index.Append stream head meta [ entry ] cancellation with
                | Ok _
                | Error(Duplicate _) -> added <- true
                | Error(Conflict _) -> ()
        }

    /// Reads a decision's stream, puts its state into the projection, and indexes its events that open
    /// it, change its status or promote it and whose sequence numbers `wanted` selects. Returns its state.
    let private refreshWhere
        (store: WorkingStore)
        (decision: DecisionId)
        (wanted: int64 -> bool)
        (cancellation: CancellationToken)
        : Task<DecisionState> =
        task {
            let! events = readAll store.Log (LedgerMachine.stream store.Id decision) cancellation
            let entries = ResizeArray<Recorded<StoredEvent> * IndexEntry>()
            let mutable state = Decision.initial

            for recorded in events do
                state <- Decision.evolve state recorded.Event

                match LedgerIndex.change recorded.Event.Event, state.Decision with
                | Some change, Some record when wanted recorded.Seq ->
                    entries.Add(
                        recorded,
                        {
                            Decision = decision
                            Seq = recorded.Seq
                            Change = change
                            Scope = record.Scope
                            Status = record.Status
                            Hash = None
                        }
                    )
                | _ -> ()

            match state.Decision with
            | Some record -> store.Update(LedgerIndex.upsert (LedgerIndex.entryOf record state.Seq))
            | None -> ()

            for recorded, entry in entries do
                do!
                    addEntry
                        store
                        recorded.Ref
                        (LedgerIndex.key recorded.Ref)
                        recorded.Event.At
                        recorded.Event.By
                        entry
                        cancellation

            return state
        }

    /// Reads a decision's stream, puts its state into the projection, and indexes its events after
    /// `after` that open it, change its status or promote it. Returns its state.
    let refreshTask
        (store: WorkingStore)
        (decision: DecisionId)
        (after: int64)
        (cancellation: CancellationToken)
        : Task<DecisionState> =
        refreshWhere store decision (fun seq -> seq > after) cancellation

    /// `refreshTask` as an effect.
    let refresh<'R when 'R :> IScope>
        (store: WorkingStore)
        (decision: DecisionId)
        (after: int64)
        : Eff<'R, DecisionState> =
        fun env -> refreshTask store decision after env.Scope.Cancellation

    /// Indexes a decision's opening before it is appended, with the entry `refresh` would add for it
    /// (an opening is its decision's first event, so the key is the same): a host that stops between the
    /// opening and its refresh still finds the decision at its next start. An entry whose decision never
    /// opened is skipped there.
    let indexOpening<'R when 'R :> IScope>
        (store: WorkingStore)
        (decision: DecisionId)
        (scope: Scope)
        (at: int64)
        (by: string)
        : Eff<'R, unit> =
        fun env ->
            let opening = EventRef.create (LedgerMachine.stream store.Id decision) 1L

            addEntry
                store
                opening
                (LedgerIndex.key opening)
                at
                by
                {
                    Decision = decision
                    Seq = 1L
                    Change = IndexChange.Opened
                    Scope = scope
                    Status = DecisionStatus.Open
                    Hash = None
                }
                env.Scope.Cancellation

    /// Records that events of a decision's stream are in the git store (T302e): an `InGit` entry for each
    /// event of `chain` (the decision's stream, read whole, so each entry carries the decision's scope and
    /// status after its event) whose hash `hashes` holds and the store has not recorded yet, keyed
    /// `<stream>#<seq>/git` (`LedgerIndex.gitKey`). Recording an event again changes nothing.
    let recordInGit<'R when 'R :> IScope>
        (store: WorkingStore)
        (chain: Recorded<StoredEvent> list)
        (hashes: Set<EventHash>)
        : Eff<'R, unit> =
        fun env ->
            task {
                let mutable state = Decision.initial

                for recorded in chain do
                    state <- Decision.evolve state recorded.Event
                    let stored = recorded.Event

                    let known =
                        store.InGit |> Map.tryFind stored.Decision |> Option.defaultValue Set.empty

                    match state.Decision with
                    | Some record when hashes.Contains stored.Hash && not (known.Contains stored.Hash) ->
                        do!
                            addEntry
                                store
                                recorded.Ref
                                (LedgerIndex.gitKey recorded.Ref)
                                stored.At
                                stored.By
                                {
                                    Decision = stored.Decision
                                    Seq = recorded.Seq
                                    Change = IndexChange.InGit
                                    Scope = record.Scope
                                    Status = record.Status
                                    Hash = Some stored.Hash
                                }
                                env.Scope.Cancellation

                        store.MarkInGit(stored.Decision, stored.Hash)
                    | _ -> ()
            }

    /// Sets where each decision's history in the git store is now (`Projection.Git`, T302g: `GitSync.compare`):
    /// in memory only. Setting the same again changes nothing (and wakes no watcher).
    let setGit (store: WorkingStore) (git: Map<DecisionId, GitStatus>) : unit =
        if store.Projection.Git <> git then
            store.Update(fun projection -> { projection with Git = git })

    /// The commit a workspace's code spans were last followed to (T302h: `GitAnchors.followHead`'s baseline),
    /// by the workspace's key (sha256 of its absolute path); `None` before its first.
    let anchoredAt (store: WorkingStore) (workspace: string) : string option = store.Baseline workspace

    /// Records that a workspace's code spans were followed from `from` (`None`: nothing followed, HEAD is
    /// the first baseline) to `head` (T302h): an entry of the git-anchors stream, keyed by the transition and
    /// how many times the workspace made it before (`GitAnchored.key`), so recording it again changes nothing.
    let recordAnchoredAt<'R when 'R :> IClock and 'R :> IScope>
        (store: WorkingStore)
        (workspace: string)
        (from: string option)
        (head: string)
        : Eff<'R, unit> =
        eff {
            let! now = Clock.now

            let entry =
                {
                    Workspace = workspace
                    From = from
                    To = head
                }

            let times = store.Transitions(workspace, Option.defaultValue "" from, head)

            let meta =
                {
                    At = now
                    By = Attribution.system Via
                    Key = GitAnchored.key entry times
                    Cause = None
                }

            let append: Eff<'R, unit> =
                fun env ->
                    task {
                        let stream = GitAnchored.stream store.Id
                        let mutable added = false

                        while not added do
                            let! at = store.GitAnchors.Head stream env.Scope.Cancellation

                            match! store.GitAnchors.Append stream at meta [ entry ] env.Scope.Cancellation with
                            | Ok _
                            | Error(Duplicate _) -> added <- true
                            | Error(Conflict _) -> ()
                    }

            do! append
            store.MarkAnchored entry
        }

    /// Makes `old` an alias of the repository id `id` in the projection (`LedgerIndex.alias`, T302a): in
    /// memory only, so the host sets it again after every start. Setting it again changes nothing.
    let alias (store: WorkingStore) (old: string) (id: string) : unit =
        if old <> id && store.Projection.Aliases.TryFind old <> Some id then
            store.Update(LedgerIndex.alias old id)

    /// A working store on the host's event store, its projection rebuilt from the index stream and the
    /// decisions' streams. Each decision's events that the index lacks are indexed (any of them, not only
    /// those after its last entry), so the entries a host lost between an append and its refresh are
    /// added again.
    let start<'R when 'R :> IScope> (id: string) (log: EventLog<Payload>) : Eff<'R, WorkingStore> =
        fun env ->
            task {
                let cancellation = env.Scope.Cancellation

                let store =
                    WorkingStore(
                        id,
                        EventLog.typed LedgerMachine.schema log,
                        EventLog.typed LedgerIndex.schema log,
                        EventLog.typed GitAnchored.schema log
                    )

                // Where each workspace's code spans were followed to (T302h).
                let! anchored = readAll store.GitAnchors (GitAnchored.stream id) cancellation

                for recorded in anchored do
                    store.MarkAnchored recorded.Event

                let! all = readAll store.Index (LedgerIndex.stream id) cancellation

                // `InGit` entries say where events are, not where decisions stand: the exporter reads them.
                let inGit, entries =
                    all
                    |> List.partition (fun recorded -> recorded.Event.Change = IndexChange.InGit)

                for recorded in inGit do
                    match recorded.Event.Hash with
                    | Some hash -> store.MarkInGit(recorded.Event.Decision, hash)
                    | None -> ()

                let order, indexed =
                    entries
                    |> List.fold
                        (fun (order, indexed: Map<DecisionId, Set<int64>>) recorded ->
                            let entry = recorded.Event

                            match indexed.TryFind entry.Decision with
                            | Some seqs -> order, indexed.Add(entry.Decision, seqs.Add entry.Seq)
                            | None -> entry.Decision :: order, indexed.Add(entry.Decision, Set.singleton entry.Seq))
                        ([], Map.empty)

                for decision in List.rev order do
                    let seqs = indexed[decision]

                    let! _ =
                        refreshWhere store decision (fun seq -> not (seqs.Contains seq)) cancellation

                    ()

                return store
            }

    /// The decisions a query selects now, in id order.
    let private selected (store: WorkingStore) (query: ScopeQuery) : DecisionId list =
        store.Projection.Decisions
        |> Map.toList
        |> List.filter (fun (id, entry) -> ScopeQuery.selects query id entry.Record.Scope)
        |> List.map fst

    /// At most `max` events of the decisions a query selects, after the cursor (`LedgerStore.Read`).
    let read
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
                    Skipped = []
                }
        }

    /// Completes when one of the streams is past its position (the others' waits are cancelled).
    let private waitAny
        (store: WorkingStore)
        (changed: Task)
        (waits: (StreamId * int64) list)
        (cancellation: CancellationToken)
        : Task<unit> =
        task {
            use linked = CancellationTokenSource.CreateLinkedTokenSource cancellation
            let cancelled = TaskCompletionSource<unit>()
            use _ = linked.Token.Register(fun () -> cancelled.TrySetResult() |> ignore)

            let pending =
                waits
                |> List.map (fun (stream, after) -> store.Log.WaitPast stream after linked.Token :> Task)

            let! _ = Task.WhenAny(changed :: (cancelled.Task :> Task) :: pending)
            linked.Cancel()
            cancellation.ThrowIfCancellationRequested()
        }

    /// As `read`, but waits until there is an event after the cursor (`LedgerStore.Watch`).
    let watch
        (store: WorkingStore)
        (query: ScopeQuery)
        (cursor: LedgerCursor)
        (max: int)
        (cancellation: CancellationToken)
        : Task<LedgerPage> =
        task {
            let mutable result = None

            while result.IsNone do
                // Before reading: a decision that opens or is promoted meanwhile changes the projection.
                let changed = store.Changed
                let! page = read store query cursor max cancellation

                if page.Events.IsEmpty then
                    let waits =
                        (selected store query
                         |> List.map (fun decision ->
                             LedgerMachine.stream store.Id decision, LedgerCursor.position decision cursor))

                    do! waitAny store changed waits cancellation
                else
                    result <- Some page

            return result.Value
        }
