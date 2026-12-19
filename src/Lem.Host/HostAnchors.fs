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

    /// The files a turn changed that decisions `visible` here are anchored to, as they were before the
    /// turn's first change and after its last: the net change, one snapshot diff for the whole turn.
    let changedFiles
        (ledger: LedgerService<HostEnv>)
        (visible: Lem.Ledger.Scope -> bool)
        (snapshots: Snapshots)
        (journal: StepEvent list)
        (turn: int)
        : Eff<HostEnv, Result<ChangedFile list, SnapshotError>> =
        effResult {
            match AgentChanges.spans (Some turn) journal with
            | [] -> return []
            | spans ->
                let first = (List.head spans).Before
                let last = (List.last spans).After
                let! changes = AgentChanges.diff snapshots first last

                let anchored =
                    Anchoring.anchored ledger visible (changes |> List.map _.Path) |> Set.ofList

                let changed = ResizeArray<ChangedFile>()

                for change in changes |> List.filter (fun c -> anchored.Contains c.Path) do
                    let! before = show snapshots first change.Path
                    let! after = show snapshots last change.Path

                    changed.Add
                        {
                            Path = change.Path
                            Before = before
                            After = after
                        }

                return List.ofSeq changed
        }

    /// Follows the anchors of the decisions the turn's session sees (its own and the repository `repo`'s)
    /// through the files the turn changed. Returns at once when none of them has a code span that is not
    /// lost; else reads the session's step journal (`journalOf`; the whole journal: it has no index by turn)
    /// and its workspace snapshots (`snapshotsOf`). A failure is traced; the turn is not affected.
    let afterTurn
        (ledger: LedgerService<HostEnv>)
        (snapshotsOf: string -> Eff<HostEnv, Result<Snapshots, string>>)
        (journalOf: string -> Eff<HostEnv, StepEvent list>)
        (repo: string option)
        (turn: TurnStart)
        : Eff<HostEnv, unit> =
        let visible = LedgerHands.visible turn.Session repo

        if not (Anchoring.anyAnchored ledger visible) then
            Eff.ret ()
        else
            eff {
                match! snapshotsOf turn.Session with
                | Error reason ->
                    do!
                        Trace.warning
                            "ledger.anchors.unavailable"
                            [ Attr.text "session" turn.Session; Attr.text "reason" reason ]
                | Ok snapshots ->
                    let! journal = journalOf turn.Session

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
