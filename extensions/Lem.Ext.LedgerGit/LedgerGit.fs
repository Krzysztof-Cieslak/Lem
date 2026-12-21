/// `lem.ledger.git` (spec §12.5, T302d): the `git` ledger store provider. A workspace opts in with a
/// `.lem/ledger` directory (`GitLayout.Directory`); the store keeps one file per stored event there,
/// `.lem/ledger/<decision id>/<hex>.json` (`GitLayout`), for git to carry: it never stages or commits.
/// - `Append` checks the events as every store does, refuses path-shaped repository ids and ids that
///   are not a file name (D15), and writes each new event to a temporary file it then moves into place:
///   a file is never overwritten. Before it writes, it adds the directory's `.gitignore` when it is missing
///   (`GitLayout.IgnoreFile`), so `git add` never lists a temporary file.
/// - `Read` parses the files (`GitLayout.parseAt`, so `Codecs.readStored`), orders each decision's events
///   topologically, and reports the files it skips (`LedgerPage.Skipped`).
/// - `Watch` wakes on its own appends and polls the directory on the clock for files others brought
///   (a pull, a checkout).
/// What is exported is the host's choice (`Export.exportable`, T302e). A native extension built only on the
/// public SDK. See README.md and docs/modules/ledger.md.
module Lem.Ext.LedgerGit.LedgerGit

open System
open System.Threading
open System.Threading.Tasks
open Lem
open Lem.Effects
open Lem.Ledger
open Lem.Sdk

/// The extension's id: `lem.ledger.git`.
let id = Product.extensionId "ledger.git"

/// The provider's and its stores' id.
[<Literal>]
let Name = "git"

/// How often a watch at the head lists the directory again for files it did not write.
let pollInterval = TimeSpan.FromSeconds 2.0

/// The store's directory under a workspace.
let directoryIn (workspace: string) : string =
    IO.Path.Combine(Array.append [| workspace |] (GitLayout.Directory.Split '/'))

let private hex (c: char) =
    (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')

/// Whether a directory's name is a decision id (`d-` and 16 lowercase hex digits).
let private isDecisionId (name: string) =
    name.Length = 18
    && name.StartsWith("d-", StringComparison.Ordinal)
    && Seq.forall hex (name.Substring 2)

/// The repository scopes events name: where a decision opened and where it was promoted to.
let private repoScopes (events: StoredEvent list) : RepoScope list =
    events
    |> List.choose (fun stored ->
        match stored.Event with
        | DecisionEvent.Opened { Scope = Scope.Repo repo }
        | DecisionEvent.Promoted(Scope.Repo repo) -> Some repo
        | _ -> None)

/// Why events may not be written as files at all (D15): a path-shaped repository id would leak a local
/// path, and a decision id or hash that is not what `GitLayout.parsePath` reads back would name another
/// file.
let refusal (events: StoredEvent list) : string option =
    match
        repoScopes events
        |> List.tryFind (fun repo -> LedgerRepo.isPathShaped repo.Repo)
    with
    | Some repo ->
        Some(
            "the events name the repository "
            + repo.Repo
            + ", a path: a git store never keeps it (spec §12.3)"
        )
    | None ->
        events
        |> List.tryPick (fun e ->
            match GitLayout.parsePath (GitLayout.path e.Decision e.Hash) with
            | Ok(decision, hash) when decision = e.Decision && hash = e.Hash -> None
            | _ ->
                Some(
                    "the decision id "
                    + e.Decision.Value
                    + " or the hash "
                    + e.Hash.Value
                    + " does not name a file of the store"
                ))

/// What the store found in its directory: each decision's events in order, and the files it skipped.
type private Snapshot =
    {
        Decisions: Map<DecisionId, StoredEvent list>
        Skipped: string list
    }

/// A file read once: as it was listed, and what it held.
[<Struct>]
type private Seen =
    {
        Size: int64
        Modified: Instant
        Read: Result<StoredEvent, string>
    }

/// Whether every event comes after those of its parents that are among the events.
let private ordered (events: StoredEvent list) : bool =
    let all = events |> List.map _.Hash |> Set.ofList

    events
    |> List.fold
        (fun (ok, seen: Set<EventHash>) e ->
            ok
            && e.Parents |> List.forall (fun p -> seen.Contains p || not (all.Contains p)),
            seen.Add e.Hash)
        (true, Set.empty)
    |> fst

/// The order of a decision's events, and the events held back. An event is given only once every parent of
/// it is (a child whose parent's file is not there yet, mid-pull, waits for it), so a reader's position
/// never has to move back: the order it had (`before`, by hash) stays, and new events come after it in
/// topological order. Only when events it had are gone (a history rewrite) is the order topological
/// again, and positions may shift.
let order (before: EventHash list) (events: StoredEvent list) : StoredEvent list * StoredEvent list =
    let sorted = History.topological events

    // Topological order places parents first, so one pass finds the events whose ancestors are all there.
    let complete =
        sorted
        |> List.fold
            (fun (complete: Set<EventHash>) e ->
                if e.Parents |> List.forall complete.Contains then
                    complete.Add e.Hash
                else
                    complete)
            Set.empty

    let given = sorted |> List.filter (fun e -> complete.Contains e.Hash)
    let held = sorted |> List.filter (fun e -> not (complete.Contains e.Hash))
    let byHash = given |> List.map (fun e -> e.Hash, e) |> Map.ofList

    if before |> List.forall byHash.ContainsKey then
        let kept = Set.ofList before

        let stable =
            (before |> List.map (fun h -> byHash[h]))
            @ (given |> List.filter (fun e -> not (kept.Contains e.Hash)))

        (if ordered stable then stable else given), held
    else
        given, held

/// A git store over a workspace's `.lem/ledger` directory (`root`), running in its provider's environment.
type private GitStore(root: string, env: ILedgerStoreEnv) =
    /// One scan or append at a time: scans keep `seen` and `orders`, appends must not interleave.
    let gate = new SemaphoreSlim(1, 1)
    let mutable seen: Map<string, Seen> = Map.empty
    let mutable orders: Map<DecisionId, EventHash list> = Map.empty
    let signalGate = obj ()

    let mutable appended =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let within (cancellation: CancellationToken) : ILedgerStoreEnv =
        LedgerStoreEnv.withScope (Lem.Effects.Scope.ofCancellation cancellation) env

    let gated (cancellation: CancellationToken) (work: unit -> Task<'T>) : Task<'T> =
        task {
            do! gate.WaitAsync cancellation

            try
                return! work ()
            finally
                gate.Release() |> ignore
        }

    /// Reads one file, or reuses what it held when it is listed as before.
    let readFile (env: ILedgerStoreEnv) (decision: string) (entry: Entry) : Task<Result<StoredEvent, string>> =
        task {
            let relative = GitLayout.Directory + "/" + decision + "/" + entry.Name

            match seen.TryFind entry.Path with
            | Some known when known.Size = entry.Size && known.Modified = entry.Modified -> return known.Read
            | _ ->
                let! text = Fs.readText entry.Path env

                let read =
                    match text with
                    | Error e -> Error(relative + ": " + string e)
                    | Ok text ->
                        GitLayout.parseAt relative text
                        |> Result.mapError (fun e ->
                            if e.StartsWith(relative, StringComparison.Ordinal) then
                                e
                            else
                                relative + ": " + e)

                seen <-
                    seen.Add(
                        entry.Path,
                        {
                            Size = entry.Size
                            Modified = entry.Modified
                            Read = read
                        }
                    )

                return read
        }

    /// Lists the directory and reads what changed (under the gate).
    let scan (env: ILedgerStoreEnv) : Task<Snapshot> =
        task {
            let skipped = ResizeArray<string>()
            let mutable decisions = Map.empty
            let mutable listedFiles = Set.empty
            let! listed = Fs.list root env

            let directories =
                match listed with
                | Ok entries ->
                    entries
                    |> List.filter (fun e -> e.Kind = EntryKind.Directory && isDecisionId e.Name)
                | Error(NotFound _) -> []
                | Error e ->
                    skipped.Add(GitLayout.Directory + ": " + string e)
                    []

            for directory in directories do
                let! files = Fs.list directory.Path env
                let events = ResizeArray<StoredEvent>()

                match files with
                | Error(NotFound _) -> ()
                | Error e -> skipped.Add(GitLayout.Directory + "/" + directory.Name + ": " + string e)
                | Ok files ->
                    // Names starting with `.` are temporary files (the store's own, mid-append).
                    for file in
                        files
                        |> List.filter (fun f -> not (f.Name.StartsWith(".", StringComparison.Ordinal))) do
                        if file.Kind <> EntryKind.File then
                            skipped.Add(
                                GitLayout.Directory
                                + "/"
                                + directory.Name
                                + "/"
                                + file.Name
                                + ": a "
                                + string file.Kind
                                + ", not a file"
                            )
                        else
                            listedFiles <- listedFiles.Add file.Path

                            match! readFile env directory.Name file with
                            | Ok stored -> events.Add stored
                            | Error e -> skipped.Add e

                if events.Count > 0 then
                    let decision = DecisionId directory.Name

                    let inOrder, held =
                        order (orders.TryFind decision |> Option.defaultValue []) (List.ofSeq events)

                    for e in held do
                        skipped.Add(
                            GitLayout.path e.Decision e.Hash
                            + ": waiting for the files of its parents ("
                            + (e.Parents |> List.map _.Value |> String.concat ", ")
                            + ")"
                        )

                    if not inOrder.IsEmpty then
                        orders <- orders.Add(decision, inOrder |> List.map _.Hash)
                        decisions <- decisions.Add(decision, inOrder)

            // Forget files that are gone, so the cache stays the directory's size.
            seen <- seen |> Map.filter (fun path _ -> listedFiles.Contains path)

            orders <- orders |> Map.filter (fun decision _ -> decisions.ContainsKey decision)

            return
                {
                    Decisions = decisions
                    Skipped = List.ofSeq skipped
                }
        }

    let page (snapshot: Snapshot) (query: ScopeQuery) (cursor: LedgerCursor) (max: int) : LedgerPage =
        let notices = ResizeArray<LedgerNotice>()
        let mutable position = cursor

        for KeyValue(decision, events) in snapshot.Decisions do
            match (Decision.replay events).Decision with
            | Some record when ScopeQuery.selects query decision record.Scope ->
                let after = LedgerCursor.position decision position

                for seq, stored in List.indexed events do
                    let seq = int64 seq + 1L

                    if seq > after && notices.Count < max then
                        notices.Add { Seq = seq; Event = stored }
                        position <- LedgerCursor.advance decision seq position
            | _ -> ()

        {
            Events = List.ofSeq notices
            Cursor = position
            Skipped = snapshot.Skipped
        }

    /// Writes an event's file: a temporary file, then a move that fails if the file exists. A file that
    /// exists is never overwritten: it must hold the event.
    let write (env: ILedgerStoreEnv) (stored: StoredEvent) : Task<Result<unit, string>> =
        task {
            let relative = GitLayout.path stored.Decision stored.Hash
            let directory = IO.Path.Combine(root, stored.Decision.Value)
            let name = relative.Substring(relative.LastIndexOf '/' + 1)
            let target = IO.Path.Combine(directory, name)
            let temporary = IO.Path.Combine(directory, "." + name + ".tmp")

            match! Fs.createDirectory directory env with
            | Error e -> return Error("cannot create " + directory + ": " + string e)
            | Ok() ->
                match! Fs.writeText temporary (GitLayout.render stored) env with
                | Error e -> return Error("cannot write " + temporary + ": " + string e)
                | Ok() ->
                    match! Fs.move temporary target env with
                    | Ok() -> return Ok()
                    | Error e ->
                        let! _ = Fs.delete temporary env
                        let! existing = Fs.readText target env

                        match existing |> Result.mapError string |> Result.bind (GitLayout.parseAt relative) with
                        | Ok there when there.Hash = stored.Hash -> return Ok()
                        | _ ->
                            return
                                Error(
                                    relative
                                    + " exists and does not hold the event: it is never overwritten ("
                                    + string e
                                    + ")"
                                )
        }

    /// Writes the store's `.gitignore` (`GitLayout.IgnoreFile`) when it is missing, before the temporary files
    /// of an append: a workspace opted in before the file existed gets it at its next export, and a file a
    /// person changed stays as it is. Best effort: the events are written also when it cannot be.
    let ensureIgnore (env: ILedgerStoreEnv) : Task<unit> =
        task {
            let path = IO.Path.Combine(root, GitLayout.IgnoreFile)

            match! Fs.stat path env with
            | Error(NotFound _) ->
                let! _ = Fs.writeText path GitLayout.ignoreText env
                ()
            | _ -> ()
        }

    let append (events: StoredEvent list) (cancellation: CancellationToken) =
        gated cancellation (fun () ->
            task {
                let env = within cancellation

                match History.check events with
                | Error reason -> return Error(LedgerAppendError.Invalid reason)
                | Ok decision ->
                    match refusal events with
                    | Some reason -> return Error(LedgerAppendError.Refused reason)
                    | None ->
                        let! snapshot = scan env
                        let existing = snapshot.Decisions.TryFind decision |> Option.defaultValue []
                        let known = existing |> List.map _.Hash |> Set.ofList
                        let head = existing |> List.tryLast |> Option.map _.Hash
                        let hashes = events |> List.map _.Hash
                        let fresh = events |> List.filter (fun e -> not (known.Contains e.Hash))

                        match fresh with
                        | [] -> return Ok hashes
                        | first :: _ when existing.IsEmpty && not first.Parents.IsEmpty ->
                            return Error(LedgerAppendError.Conflict(decision, head))
                        | first :: _ when existing.IsEmpty && not first.Event.IsOpened ->
                            return Error(LedgerAppendError.Invalid "a decision's first event is its opening")
                        | _ when (History.unknownParent known fresh).IsSome ->
                            return Error(LedgerAppendError.Conflict(decision, head))
                        | _ ->
                            let mutable failure = None
                            do! ensureIgnore env

                            for stored in fresh do
                                if failure.IsNone then
                                    match! write env stored with
                                    | Ok() -> ()
                                    | Error e -> failure <- Some e

                            lock signalGate (fun () ->
                                appended.TrySetResult() |> ignore

                                appended <-
                                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously))

                            match failure with
                            | Some e -> return Error(LedgerAppendError.Refused e)
                            | None -> return Ok hashes
            })

    let read (query: ScopeQuery) (cursor: LedgerCursor) (max: int) (cancellation: CancellationToken) =
        gated cancellation (fun () ->
            task {
                let! snapshot = scan (within cancellation)
                return page snapshot query cursor max
            })

    let watch (query: ScopeQuery) (cursor: LedgerCursor) (max: int) (cancellation: CancellationToken) =
        task {
            let mutable result = None

            while result.IsNone do
                // Before reading: an append meanwhile completes this signal.
                let signal = lock signalGate (fun () -> appended.Task)
                let! page = read query cursor max cancellation

                if page.Events.IsEmpty then
                    use poll = CancellationTokenSource.CreateLinkedTokenSource cancellation
                    let delay = env.Clock.Delay pollInterval poll.Token
                    let! _ = Task.WhenAny(signal :> Task, delay :> Task)
                    poll.Cancel()

                    try
                        do! delay
                    with :? OperationCanceledException ->
                        ()

                    cancellation.ThrowIfCancellationRequested()
                else
                    result <- Some page

            return result.Value
        }

    member _.Store: LedgerStore =
        {
            Id = Name
            Append = append
            Read = read
            Watch = watch
        }

/// Opens the store of a workspace: `None` without its `.lem/ledger` directory (not opted in).
let openAt (site: LedgerStoreSite) : Eff<ILedgerStoreEnv, Result<LedgerStore option, string>> =
    fun env ->
        task {
            if not (LedgerRepo.isPortable site.Repo) then
                return
                    Error(
                        "the repository id "
                        + site.Repo
                        + " is not portable: a git store keeps only portable ids"
                    )
            else
                let root = directoryIn site.Workspace

                match! Fs.stat root env with
                | Error(NotFound _) -> return Ok None
                | Error e -> return Error(string e)
                | Ok entry when entry.Kind <> EntryKind.Directory ->
                    return Error(GitLayout.Directory + " is a " + string entry.Kind + ", not a directory")
                | Ok _ -> return Ok(Some (GitStore(root, env)).Store)
        }

let provider: LedgerStoreProvider =
    {
        Id = Name
        Description = "The decision ledger's settled history as files under .lem/ledger, for git to carry."
        Open = openAt
    }

/// The manifest: one `ledger-store` contribution, `git`.
let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description = Some "The decision ledger in git: settled decisions as files under .lem/ledger."
        Contributions = [ Declare.contribution LedgerStores.contributionType Name ]
    }

let extension: Extension =
    {
        Manifest = manifest
        Activate = Eff.ret (Activation.create [ Contribution.create LedgerStores.contributionType Name provider ] [])
    }
