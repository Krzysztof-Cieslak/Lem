namespace Lem.Host

open Lem.Effects
open Lem.Envd
open Lem.CodeAct
open Lem.Machines
open Lem.Machines.Host
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Ledger.Host

/// The host's anchoring hook (T301i, D9): at the end of each turn (`Anchoring.runner` around the turn
/// runner), the files the turn changed (`AgentChanges`, from its step journal's snapshots, as
/// `session/changes` shows them) that decisions the session sees are anchored to are read before and
/// after the turn from its snapshots, and their code spans followed (`Anchoring.follow`), keyed by the
/// turn's start event: `<turn EventRef>/reanchor/<decision>/<path>`.
[<RequireQualifiedAccess>]
module HostAnchors =
    let private show (snapshots: Snapshots) (at: SnapshotRef) (path: string) =
        fun (env: HostEnv) -> snapshots.Show at path env.Scope.Cancellation

    /// The files a turn changed that decisions `visible` here are anchored to, before and after the turn.
    let changedFiles
        (ledger: LedgerService<HostEnv>)
        (visible: Lem.Ledger.Scope -> bool)
        (snapshots: Snapshots)
        (journal: StepEvent list)
        (turn: int)
        : Eff<HostEnv, Result<ChangedFile list, SnapshotError>> =
        effResult {
            let! files = AgentChanges.files snapshots (AgentChanges.spans (Some turn) journal)

            let anchored =
                Anchoring.anchored ledger visible (files |> List.map _.Path) |> Set.ofList

            let changed = ResizeArray<ChangedFile>()

            for file in files |> List.filter (fun f -> anchored.Contains f.Path) do
                let! before = show snapshots file.Before file.Path
                let! after = show snapshots file.After file.Path

                changed.Add
                    {
                        Path = file.Path
                        Before = before
                        After = after
                    }

            return List.ofSeq changed
        }

    /// Follows the anchors of the decisions the turn's session sees (its own and the repository `repo`'s)
    /// through the files the turn changed. `snapshotsOf` gives a session's workspace snapshots and
    /// `journalOf` its step journal. A failure is traced; the turn is not affected.
    let afterTurn
        (ledger: LedgerService<HostEnv>)
        (snapshotsOf: string -> Eff<HostEnv, Result<Snapshots, string>>)
        (journalOf: string -> Eff<HostEnv, StepEvent list>)
        (repo: string option)
        (turn: TurnStart)
        : Eff<HostEnv, unit> =
        eff {
            match! snapshotsOf turn.Session with
            | Error reason ->
                do!
                    Trace.warning
                        "ledger.anchors.unavailable"
                        [ Attr.text "session" turn.Session; Attr.text "reason" reason ]
            | Ok snapshots ->
                let! journal = journalOf turn.Session
                let visible = LedgerHands.visible turn.Session repo

                match! changedFiles ledger visible snapshots journal turn.Turn with
                | Error e ->
                    do!
                        Trace.warning
                            "ledger.anchors.unavailable"
                            [ Attr.text "session" turn.Session; Attr.text "reason" (string e) ]
                | Ok [] -> ()
                | Ok files ->
                    let cause = string (EventRef.create (Session.stream turn.Session) turn.Seq)
                    let! _ = LedgerService.within ledger (Anchoring.follow ledger visible cause files)
                    ()
        }
