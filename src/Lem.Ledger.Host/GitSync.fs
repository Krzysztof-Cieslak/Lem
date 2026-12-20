namespace Lem.Ledger.Host

open System
open System.Threading
open System.Threading.Tasks
open Lem.Effects
open Lem.Machines.Host
open Lem.Sdk
open Lem.Ledger

/// What exporting a decision to the git store did (`GitSync.exportDecision`).
[<RequireQualifiedAccess>]
type GitExport =
    /// Nothing to write: no exportable prefix (an open or session decision, a repository id that is not
    /// portable), or every event of it was in git once.
    | Nothing
    /// These events were appended to the git store (files there already change nothing) and recorded `InGit`.
    | Wrote of hashes: EventHash list
    /// Never exported: the decision names a path-shaped repository (spec §12.3), or the store refused it.
    | Refused of reason: string
    /// The store could not take the events (a missing parent, a failed write): tried again at the
    /// decision's next trigger or the host's next start.
    | Failed of reason: string

    override this.ToString() =
        match this with
        | Nothing -> "nothing"
        | Wrote hashes -> "wrote " + string hashes.Length + " events"
        | Refused reason -> "refused: " + reason
        | Failed reason -> "failed: " + reason

/// The host's exporter to the workspace's git store (T302e), as `GitSync.start` runs it: how far it has
/// followed each decision. Stop it with `GitSync.stop`.
[<Sealed>]
type GitExporter internal (stopping: CancellationTokenSource) =
    let gate = obj ()
    let mutable seen = LedgerCursor.start
    let mutable running: Task = Task.CompletedTask
    let mutable covered: Map<DecisionId, int64> = Map.empty
    let mutable exports = 0

    /// How many times the exporter read a decision's chain to export it: once per decision at a start
    /// (catch-up), then once per new trigger.
    member _.Exports: int = lock gate (fun () -> exports)

    /// How many events of a decision the last export read: triggers up to there were covered by it.
    member internal _.Covered(decision: DecisionId) : int64 =
        lock gate (fun () -> covered |> Map.tryFind decision |> Option.defaultValue 0L)

    member internal _.Cover(decision: DecisionId, length: int64) =
        lock gate (fun () ->
            exports <- exports + 1

            covered <-
                covered
                |> Map.add decision (max length (covered |> Map.tryFind decision |> Option.defaultValue 0L)))

    /// How many events of each decision the exporter has handled.
    member _.Seen: LedgerCursor = lock gate (fun () -> seen)

    member internal _.Advance(decision: DecisionId, seq: int64) =
        lock gate (fun () -> seen <- LedgerCursor.advance decision seq seen)

    member internal _.Stopping = stopping

    member internal _.Running
        with get () = running
        and set (task: Task) = running <- task

    override _.ToString() = "GitExporter"

/// What importing the git store into the working store did (`GitSync.importFrom`, T302f).
type GitImport =
    {
        /// Whether the store was read: false when the workspace's fingerprint (its HEAD and the store's
        /// listing) was the one of the last import, so nothing could have changed.
        Read: bool
        /// The events each decision gained in the working store, in the order they were appended.
        Imported: Map<DecisionId, EventHash list>
        /// The decisions never imported, with why: their files name a path-shaped repository (D15).
        Refused: Map<DecisionId, string>
        /// The decisions the working store did not take, with why: a `Conflict` (an unknown parent; another
        /// history of the same decision, opened apart in two clones) or an `Invalid` chain (a malformed or
        /// hand-written file, an import the actor rejected) is tried again when the store's files change; the
        /// ledger stopping meanwhile sets `Retry`.
        Failed: Map<DecisionId, string>
        /// Whether a decision failed for a reason that may pass (the ledger stopped): the importer does not keep
        /// this import's fingerprint, so its next sync imports again.
        Retry: bool
        /// The files the store skipped, with why (`LedgerPage.Skipped`).
        Skipped: string list
    }

    /// An import that read nothing.
    static member Unchanged: GitImport =
        {
            Read = false
            Imported = Map.empty
            Refused = Map.empty
            Failed = Map.empty
            Retry = false
            Skipped = []
        }

    override this.ToString() =
        if this.Read then
            "imported "
            + string this.Imported.Count
            + " decisions ("
            + string this.Refused.Count
            + " refused, "
            + string this.Failed.Count
            + " failed)"
        else
            "unchanged"

/// Where one event's file of the git store is now (T302g), as the host's git finds it
/// (`LedgerGitFiles.locate`, Lem.Host).
[<RequireQualifiedAccess>]
type GitFile =
    /// In the working tree, or at HEAD.
    | Here
    /// Only in commits of another ref (another branch, a remote's branch, a tag).
    | Elsewhere
    /// In no ref, or only in HEAD's earlier commits (deleted or reverted on this branch).
    | Missing

    override this.ToString() =
        match this with
        | Here -> "here"
        | Elsewhere -> "elsewhere"
        | Missing -> "missing"

/// Finds where the git store's files are now (T302g): each event file's path (`GitLayout.path`, relative to
/// the workspace) and where it is; a path it leaves out is `Missing`. The host's is `LedgerGitFiles.locate`.
type GitLocate = string list -> CancellationToken -> Task<Map<string, GitFile>>

/// The host's importer from the workspace's git store (T302f), as `GitSync.importer` makes it: one import
/// at a time, each only when the workspace's fingerprint changed since the last one (D6).
[<Sealed>]
type GitImporter internal (run: CancellationToken -> Task<GitImport>, fingerprint: CancellationToken -> Task<string>) =
    let gate = new SemaphoreSlim(1, 1)
    let mutable last: string option = None
    let mutable reads = 0

    /// How many times an import read the store (its fingerprint had changed).
    member _.Reads: int = Volatile.Read &reads

    /// Imports what the git store holds that the working store lacks, unless the fingerprint is the last
    /// import's. A fingerprint is kept only once its import ran to its end without a failure to retry
    /// (`GitImport.Retry`): an import that throws, is cancelled or must be retried runs again at the next sync.
    member _.Sync(cancellation: CancellationToken) : Task<GitImport> =
        task {
            do! gate.WaitAsync cancellation

            try
                let! now = fingerprint cancellation

                if last = Some now then
                    return GitImport.Unchanged
                else
                    let! outcome = run cancellation

                    if not outcome.Retry then
                        last <- Some now

                    Interlocked.Increment &reads |> ignore
                    return outcome
            finally
                gate.Release() |> ignore
        }

    override _.ToString() = "GitImporter"

/// Exports the ledger's settled history to the workspace's git store (spec §12.5, T302e; D1, D2, D4, D5):
/// a watch of the working store's decisions in the repository's scope (its portable id) appends each
/// decision's exportable prefix (`Export.exportable`) to the git store once a trigger is in the working
/// store, and records every event it wrote (or found there) as `InGit` in the index. Events once in git are
/// never exported again, also after a restart: a file that went away is a loss to flag (T302g), not to
/// restore. The host only writes files; it never stages or commits them. Failures are traced
/// (`ledger.git.refused`, `ledger.git.failed`) and never fail the command that settled.
[<RequireQualifiedAccess>]
module GitSync =
    /// Exports one decision (as `exportDecision`), and how many events of its chain it read.
    let private exportRead<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (git: LedgerStore)
        (decision: DecisionId)
        : Eff<'R, GitExport * int64> =
        eff {
            let store = service.Store
            let! chain = EventLog.readAll store.Log (LedgerMachine.stream store.Id decision) 0L
            let length = int64 chain.Length

            match Export.exportable (chain |> List.map _.Event) with
            | Error reason -> return GitExport.Refused reason, length
            | Ok [] -> return GitExport.Nothing, length
            | Ok prefix ->
                let once = store.InGit |> Map.tryFind decision |> Option.defaultValue Set.empty
                let fresh = prefix |> List.filter (fun stored -> not (once.Contains stored.Hash))

                if fresh.IsEmpty then
                    return GitExport.Nothing, length
                else
                    let append: Eff<'R, Result<EventHash list, LedgerAppendError>> =
                        fun env -> git.Append fresh env.Scope.Cancellation

                    // Shielded: files written are recorded `InGit` also when the host stops meanwhile.
                    return!
                        Eff.shield (
                            eff {
                                match! append with
                                | Ok hashes ->
                                    do! WorkingStore.recordInGit store chain (Set.ofList hashes)
                                    return GitExport.Wrote(fresh |> List.map _.Hash)
                                | Error(LedgerAppendError.Refused reason) -> return GitExport.Refused reason
                                | Error e -> return GitExport.Failed(string e)
                            }
                        )
                        |> Eff.map (fun outcome -> outcome, length)
        }

    /// Exports one decision: its exportable prefix, without the events that were in git once. A missing
    /// parent (a file that went away, D5) is `Failed` with a `Conflict` at each of the decision's later
    /// triggers and starts, traced each time, until T302g flags the loss.
    let exportDecision<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (git: LedgerStore)
        (decision: DecisionId)
        : Eff<'R, GitExport> =
        exportRead service git decision |> Eff.map fst

    /// Traces what an export did that a person should know: `ledger.git.refused`, `ledger.git.failed`.
    let private report<'R when 'R :> ITrace and 'R :> IScope>
        (decision: DecisionId)
        (outcome: GitExport)
        : Eff<'R, unit> =
        match outcome with
        | GitExport.Refused reason ->
            Trace.warning "ledger.git.refused" [ Attr.text "decision" decision.Value; Attr.text "reason" reason ]
        | GitExport.Failed reason ->
            Trace.warning "ledger.git.failed" [ Attr.text "decision" decision.Value; Attr.text "reason" reason ]
        | GitExport.Nothing
        | GitExport.Wrote _ -> Eff.ret ()

    /// The decisions an exporter follows: those in the repository's scope (its portable id; decisions
    /// under an alias, a path, are never selected).
    let query (repo: string) : ScopeQuery =
        ScopeQuery.within (Scope.Repo { Repo = repo; Path = None })

    /// Follows the decisions in the repository's scope from the start of the working store and exports each
    /// at its triggers (`Export.isTrigger`), until the ledger stops or the scope is cancelled. An export reads
    /// the decision's whole chain, so the triggers it read are not exported again (`GitExporter.Covered`): at a
    /// start a decision is read once, not once per trigger. A defect while exporting (a store that throws) is
    /// traced as `ledger.git.failed`; the watch goes on, and the decision's next trigger tries again.
    let follow<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (git: LedgerStore)
        (repo: string)
        (exporter: GitExporter)
        : Eff<'R, LedgerCursor> =
        LedgerService.watch service (query repo) LedgerCursor.start (fun notice ->
            eff {
                let decision = notice.Event.Decision

                if Export.isTrigger notice.Event && notice.Seq > exporter.Covered decision then
                    match! Eff.catch (exportRead service git decision) with
                    | Ok(outcome, length) ->
                        exporter.Cover(decision, length)
                        do! report decision outcome
                    | Error e ->
                        let! env = Eff.ask<'R>

                        if not env.Scope.Cancellation.IsCancellationRequested then
                            do! report decision (GitExport.Failed(e.GetType().Name + ": " + e.Message))

                exporter.Advance(decision, notice.Seq)
                return true
            })

    /// Starts the exporter in the background, on the ledger's environment (`follow`).
    let start<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (git: LedgerStore)
        (repo: string)
        : GitExporter =
        let exporter = GitExporter(new CancellationTokenSource())
        let env = service.Env

        // A watch that ends with a defect (not a stop) is traced: nothing is exported until the next start.
        let running =
            eff {
                match! Eff.catch (follow service git repo exporter) with
                | Error e when not exporter.Stopping.IsCancellationRequested ->
                    do! Trace.error "ledger.git.stopped" [ Attr.text "reason" (e.GetType().Name + ": " + e.Message) ]
                | _ -> ()
            }

        exporter.Running <-
            running (
                env.WithScope
                    { env.Scope with
                        Cancellation = exporter.Stopping.Token
                    }
            )

        exporter

    /// Stops the exporter and waits for it to end (an export in flight is cancelled).
    let stop (exporter: GitExporter) : Task =
        task {
            exporter.Stopping.Cancel()
            // Its end, cancelled or not: what it did is in the index already.
            let! _ = Task.WhenAny exporter.Running
            exporter.Stopping.Dispose()
        }

    // ---- Import (T302f) -------------------------------------------------------------------------

    /// How many events one read of the git store gives at most.
    let private PageSize = 500

    /// Every event of the git store, by decision (each decision's in the store's order: topological, each
    /// after its parents), and the files it skipped.
    let private readStore<'R when 'R :> IScope>
        (git: LedgerStore)
        : Eff<'R, Map<DecisionId, StoredEvent list> * string list> =
        eff {
            let mutable cursor = LedgerCursor.start
            let mutable events: Map<DecisionId, StoredEvent list> = Map.empty
            let mutable skipped: string list = []
            let mutable reading = true

            while reading do
                let read: Eff<'R, LedgerPage> =
                    fun env -> git.Read ScopeQuery.all cursor PageSize env.Scope.Cancellation

                let! page = read
                skipped <- skipped @ (page.Skipped |> List.filter (fun s -> not (List.contains s skipped)))

                if page.Events.IsEmpty then
                    reading <- false
                else
                    for notice in page.Events do
                        let decision = notice.Event.Decision

                        events <-
                            events.Add(
                                decision,
                                notice.Event :: (events |> Map.tryFind decision |> Option.defaultValue [])
                            )

                    cursor <- page.Cursor

            return events |> Map.map (fun _ reversed -> List.rev reversed), skipped
        }

    /// What importing one decision's git chain did.
    [<RequireQualifiedAccess>]
    type private Imported =
        | Nothing
        | Appended of EventHash list
        | Refused of string
        | Failed of string
        /// A failure that may pass: the working store refused the append (the ledger stopping).
        | Retry of string

    /// Imports one decision's events from the git store (its chain there, in the store's order): those the
    /// working store lacks are appended through the working store's `LedgerStore.Append` (its actor: a fork
    /// may make the decision `Conflicted`), and every event of the chain the working store then holds is
    /// recorded `InGit`. A chain whose every event is recorded `InGit` already (the host's own exports)
    /// is skipped without reading the working store. A chain that names a path-shaped repository is refused
    /// (D15); a decision outside the repository's scope (another repository's, a session's) is left alone.
    /// A `Conflict` or an `Invalid` chain fails until the store's files change (the files decide it: retrying
    /// would defeat the D6 gate); only a refused append (the ledger stopping) is retried (`Retry`).
    let private importDecision<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (repo: string)
        (decision: DecisionId)
        (chain: StoredEvent list)
        : Eff<'R, Imported> =
        eff {
            let store = service.Store
            let stream = LedgerMachine.stream store.Id decision
            let once = store.InGit |> Map.tryFind decision |> Option.defaultValue Set.empty

            match Export.exportable chain with
            | Error reason -> return Imported.Refused reason
            // Recorded InGit only once the working store held it: nothing to append or record.
            | Ok _ when chain |> List.forall (fun e -> once.Contains e.Hash) -> return Imported.Nothing
            | Ok _ ->
                match (Decision.replay chain).Decision with
                | Some record when ScopeQuery.selects (query repo) decision record.Scope ->
                    let! existing = EventLog.readAll store.Log stream 0L
                    let known = existing |> List.map _.Event.Hash |> Set.ofList
                    let fresh = chain |> List.filter (fun e -> not (known.Contains e.Hash))

                    let append: Eff<'R, Result<EventHash list, LedgerAppendError>> =
                        fun env -> (LedgerService.ledgerStore service).Append chain env.Scope.Cancellation

                    let! appended = if fresh.IsEmpty then Eff.ret (Ok []) else append

                    // Every event of the chain the working store holds now is in git: recorded once.
                    let! after =
                        match appended with
                        | Ok(_ :: _) -> EventLog.readAll store.Log stream 0L
                        | _ -> Eff.ret existing

                    let present = after |> List.map _.Event.Hash |> Set.ofList

                    let inGit =
                        chain
                        |> List.map _.Hash
                        |> List.filter (fun h -> present.Contains h && not (once.Contains h))
                        |> Set.ofList

                    if not inGit.IsEmpty then
                        do! WorkingStore.recordInGit store after inGit

                    match appended with
                    | Ok _ when fresh.IsEmpty -> return Imported.Nothing
                    | Ok _ -> return Imported.Appended(fresh |> List.map _.Hash)
                    | Error(LedgerAppendError.Refused _ as e) -> return Imported.Retry(string e)
                    | Error e -> return Imported.Failed(string e)
                | _ -> return Imported.Nothing
        }

    /// Imports the git store into the working store (T302f): every decision of the repository's scope, its
    /// events the working store lacks appended in the store's (topological) order, so commits that a pull,
    /// a merge or a checkout brought become the ledger's: forks of a decision with different answers make it
    /// `Conflicted` until a person resolves it (`LedgerService.resolveConflict`). Every event of the git store
    /// the working store holds is recorded `InGit`, so the exporter never writes it again. Traces
    /// `ledger.git.imported`, `ledger.git.conflict` (a decision conflicted by the import),
    /// `ledger.git.refused`, `ledger.git.failed` and `ledger.git.skipped` (each file the store skipped).
    let importFrom<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (git: LedgerStore)
        (repo: string)
        : Eff<'R, GitImport> =
        eff {
            let! events, skipped = readStore git

            let mutable outcome =
                { GitImport.Unchanged with
                    Read = true
                    Skipped = skipped
                }

            for file in skipped do
                do! Trace.warning "ledger.git.skipped" [ Attr.text "file" file ]

            for KeyValue(decision, chain) in events do
                match! importDecision service repo decision chain with
                | Imported.Nothing -> ()
                | Imported.Appended hashes ->
                    outcome <-
                        { outcome with
                            Imported = outcome.Imported.Add(decision, hashes)
                        }

                    let status =
                        service.Store.Projection.Decisions
                        |> Map.tryFind decision
                        |> Option.map _.Record

                    do!
                        Trace.info
                            "ledger.git.imported"
                            [
                                Attr.text "decision" decision.Value
                                Attr.int "events" (int64 hashes.Length)
                                Attr.text "status" (status |> Option.map (_.Status >> string) |> Option.defaultValue "")
                            ]

                    match status with
                    | Some record when record.Status = DecisionStatus.Conflicted ->
                        do!
                            Trace.warning
                                "ledger.git.conflict"
                                [
                                    Attr.text "decision" decision.Value
                                    Attr.int "candidates" (int64 record.Conflict.Length)
                                ]
                    | _ -> ()
                | Imported.Refused reason ->
                    outcome <-
                        { outcome with
                            Refused = outcome.Refused.Add(decision, reason)
                        }

                    do! report decision (GitExport.Refused reason)
                | Imported.Failed reason ->
                    outcome <-
                        { outcome with
                            Failed = outcome.Failed.Add(decision, reason)
                        }

                    do! report decision (GitExport.Failed reason)
                | Imported.Retry reason ->
                    outcome <-
                        { outcome with
                            Failed = outcome.Failed.Add(decision, reason)
                            Retry = true
                        }

                    do! report decision (GitExport.Failed reason)

            return outcome
        }

    // ---- History rewrites (T302g) ---------------------------------------------------------------

    /// Where each decision's history once in git is now (T302g, D5): every event recorded `InGit` is looked
    /// up (`locate`) and the decision is `Present` when each is in the working tree or at HEAD, `Elsewhere`
    /// when some are only in commits of another ref (a branch switch: not a loss), and `Missing` with the
    /// events no longer on this branch or any other (a reset, a force-pull that dropped the commit, or files
    /// deleted or reverted on this branch). The
    /// result is put in the projection (`Projection.Git`, in memory only, so a restart compares again) and
    /// every missing decision is traced (`ledger.git.history-missing`). Nothing is ever written back to git:
    /// restoring lost history is a person's act.
    let compare<'R when 'R :> ITrace and 'R :> IScope>
        (store: WorkingStore)
        (locate: GitLocate)
        : Eff<'R, Map<DecisionId, GitStatus>> =
        eff {
            let inGit = store.InGit

            let paths =
                [
                    for KeyValue(decision, hashes) in inGit do
                        for hash in hashes -> GitLayout.path decision hash
                ]

            let find: Eff<'R, Map<string, GitFile>> =
                fun env ->
                    if paths.IsEmpty then
                        Task.FromResult Map.empty
                    else
                        locate paths env.Scope.Cancellation

            let! found = find

            let statuses =
                inGit
                |> Map.map (fun decision hashes ->
                    let at (hash: EventHash) =
                        found
                        |> Map.tryFind (GitLayout.path decision hash)
                        |> Option.defaultValue GitFile.Missing

                    match hashes |> Seq.filter (fun hash -> at hash = GitFile.Missing) |> List.ofSeq with
                    | _ :: _ as missing -> GitStatus.Missing missing
                    | [] when hashes |> Seq.exists (fun hash -> at hash = GitFile.Elsewhere) -> GitStatus.Elsewhere
                    | [] -> GitStatus.Present)

            WorkingStore.setGit store statuses

            for KeyValue(decision, status) in statuses do
                match status with
                | GitStatus.Missing hashes ->
                    do!
                        Trace.warning
                            "ledger.git.history-missing"
                            [
                                Attr.text "decision" decision.Value
                                Attr.int "events" (int64 hashes.Length)
                                Attr.text "hashes" (hashes |> List.map _.Value |> String.concat " ")
                            ]
                | GitStatus.Present
                | GitStatus.Elsewhere -> ()

            return statuses
        }

    /// The host's importer (`GitImporter`): imports (`importFrom`) on the ledger's environment, with the
    /// caller's cancellation, when `fingerprint` (the workspace's HEAD and the store's listing, D6) changed
    /// since the last import, then compares the history once in git with where its files are now
    /// (`compare` with `locate`, T302g), and follows the repository's code spans over the commits that HEAD
    /// moved through (`GitAnchors.afterImport` with `anchoring`, T302h). A defect while importing or comparing (a store that throws) is
    /// traced as `ledger.git.failed` and the import is tried again at the next sync.
    let importer<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (git: LedgerStore)
        (repo: string)
        (locate: GitLocate)
        (anchoring: GitAnchoring option)
        (fingerprint: CancellationToken -> Task<string>)
        : GitImporter =
        let run (cancellation: CancellationToken) : Task<GitImport> =
            let env = service.Env

            let importAndCompare =
                eff {
                    let! outcome = importFrom service git repo
                    let! _ = compare service.Store locate

                    match anchoring with
                    | Some anchoring -> do! GitAnchors.afterImport service repo anchoring outcome.Imported
                    | None -> ()

                    return outcome
                }

            (eff {
                match! Eff.catch importAndCompare with
                | Ok outcome -> return outcome
                | Error e when cancellation.IsCancellationRequested -> return raise e
                | Error e ->
                    do!
                        Trace.warning
                            "ledger.git.failed"
                            [ Attr.text "reason" ("import: " + e.GetType().Name + ": " + e.Message) ]

                    return raise e
            }) (
                env.WithScope
                    { env.Scope with
                        Cancellation = cancellation
                    }
            )

        GitImporter(run, fingerprint)

    /// Brings the working store up to date with the git store now (`GitImporter.Sync`), in any environment:
    /// at a turn's start, before a client's reads. A failed import is traced (`importer`) and never fails
    /// the caller; a cancelled one ends with the caller's cancellation.
    let sync<'S when 'S :> IScope> (importer: GitImporter) : Eff<'S, unit> =
        fun env ->
            task {
                try
                    let! _ = importer.Sync env.Scope.Cancellation
                    ()
                with
                | e when env.Scope.Cancellation.IsCancellationRequested -> raise e
                | _ -> ()
            }

    /// A turn runner that imports from the git store (`sync`) when each turn starts, so the turn's agent
    /// sees decisions a pull, merge or checkout brought (T302f, D6).
    let runner<'R when 'R :> IScope>
        (importer: GitImporter)
        (inner: Lem.Sessions.Host.TurnRunner<'R>)
        : Lem.Sessions.Host.TurnRunner<'R> =
        { inner with
            Run =
                fun context ->
                    eff {
                        do! sync importer
                        return! inner.Run context
                    }
        }
