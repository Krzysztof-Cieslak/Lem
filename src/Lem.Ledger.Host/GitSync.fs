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
