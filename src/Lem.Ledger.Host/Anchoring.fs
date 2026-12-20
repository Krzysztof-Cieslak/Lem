namespace Lem.Ledger.Host

open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Sessions.Host
open Lem.Ledger

/// A file a turn changed: its text before the turn's first change of it and after its last (`None`: the
/// file is absent), as the turn's snapshots have it (T301i).
type ChangedFile =
    {
        /// Repo-relative, with `/`.
        Path: string
        Before: string option
        After: string option
    }

    override this.ToString() = this.Path

/// What following anchors did to one decision's code spans in one file.
type AnchorsFollowed =
    {
        Decision: DecisionId
        Path: string
        /// The spans that moved, where they are now (`Reanchored`).
        Moved: Anchor list
        /// The spans lost (`AnchorLost`).
        Lost: Anchor list
        /// Why the ledger refused a command, if it did.
        Refused: LedgerError option
    }

    override this.ToString() =
        this.Decision.Value
        + " "
        + this.Path
        + ": "
        + string this.Moved.Length
        + " moved, "
        + string this.Lost.Length
        + " lost"

/// How anchors are followed (`ledger.anchors.follow`).
[<RequireQualifiedAccess>]
type FollowMode =
    /// At the end of each turn, over the files it changed.
    | Turn
    /// Never: only the lazy checks of `relevant` and `check` see moved and changed spans.
    | Off

    override this.ToString() =
        match this with
        | Turn -> "turn"
        | Off -> "off"

/// The host's anchoring reactor (spec §12.4, T301i, D9): at the end of a turn, the code spans of the
/// decisions a session sees in the files the turn changed are followed (`Anchors.follow`) from before to
/// after the turn; spans that moved are reanchored and broken ones lost, as `Actor.Agent ledger.anchors`
/// (D11), each command keyed by the turn and the decision and path, so a turn recovered after a crash
/// sends nothing twice. Following again from the state it left changes nothing either: a moved span is
/// unchanged at its new lines, and a lost one is not followed.
[<RequireQualifiedAccess>]
module Anchoring =
    /// Who the reactor sends as: `Actor.Agent ledger.anchors`, attributed to the system, with the key.
    let caller (key: string) : LedgerCaller =
        {
            Actor = Actor.Agent Decision.Anchorer
            By = Attribution.system Decision.Anchorer
            Key = Some key
        }

    let private live (record: DecisionRecord) =
        record.Status = DecisionStatus.Open || record.Status = DecisionStatus.Settled

    /// A decision's current code spans in a path that are not lost.
    let spansIn (record: DecisionRecord) (path: string) : Anchor list =
        record.Anchors
        |> List.filter (fun anchor ->
            match anchor with
            | Anchor.CodeSpan(p, _, _) -> p = path && not (List.contains anchor record.Lost)
            | _ -> false)

    /// What following a decision's code spans through a change of a file comes to: the spans that moved
    /// (at their new lines) and those lost.
    let followIn (record: DecisionRecord) (file: ChangedFile) : Anchor list * Anchor list =
        // Each file split once for all its spans.
        let before = file.Before |> Option.map Anchors.lines
        let after = file.After |> Option.map Anchors.lines

        let followed =
            spansIn record file.Path
            |> List.map (fun anchor ->
                anchor,
                match anchor, after with
                | _, None -> Followed.Lost
                | Anchor.CodeSpan(_, span, digest), Some now -> Anchors.followLines span digest before now
                | _ -> Followed.Unchanged)

        let moved =
            followed
            |> List.choose (fun (anchor, f) ->
                match f with
                | Followed.Moved span -> Some(Anchors.moveTo span anchor)
                | _ -> None)

        let lost =
            followed
            |> List.choose (fun (anchor, f) ->
                match f with
                | Followed.Lost -> Some anchor
                | _ -> None)

        moved, lost

    /// The open and settled decisions, among those `visible` here (by scope), with a code span (not lost)
    /// in a path.
    let decisionsAt<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (visible: Scope -> bool)
        (path: string)
        : DecisionRecord list =
        LedgerService.anchoredAt service path
        |> List.filter (fun record -> live record && visible record.Scope && not (spansIn record path).IsEmpty)

    /// Whether any open or settled decision visible here has a code span that is not lost: when none has,
    /// a turn's end has nothing to follow, and reads no journal and no snapshot.
    let anyAnchored<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (visible: Scope -> bool)
        : bool =
        LedgerService.anchored service
        |> List.exists (fun record ->
            live record
            && visible record.Scope
            && record.Anchors
               |> List.exists (fun anchor ->
                   match anchor with
                   | Anchor.CodeSpan _ -> not (List.contains anchor record.Lost)
                   | _ -> false))

    /// The paths among `paths` that such decisions are anchored to: the files worth reading.
    let anchored<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (visible: Scope -> bool)
        (paths: string list)
        : string list =
        paths
        |> List.filter (fun path -> not (decisionsAt service visible path).IsEmpty)

    /// The key of a decision's commands for a file a change caused: `<cause>/reanchor/<decision>/<path>`
    /// (and `…/lost/<start>-<end>` for each span lost).
    let key (cause: string) (decision: DecisionId) (path: string) : string =
        cause + "/reanchor/" + decision.Value + "/" + path

    /// `follow` for the decisions `select` takes among those visible here; with `movesOnly`, spans that
    /// would be lost are left as they are (T302h, G1: a move to a commit that does not descend from the last
    /// one, such as a branch switch, is not a loss; the lazy checks flag the mismatch while it lasts).
    let followWith<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (visible: Scope -> bool)
        (select: DecisionRecord -> bool)
        (movesOnly: bool)
        (cause: string)
        (files: ChangedFile list)
        : Eff<'R, AnchorsFollowed list> =
        eff {
            let results = ResizeArray<AnchorsFollowed>()

            for file in files do
                for record in decisionsAt service visible file.Path |> List.filter select do
                    let moved, lost = followIn record file
                    let lost = if movesOnly then [] else lost
                    let keyed = key cause record.Id file.Path
                    let mutable refused = None

                    if not moved.IsEmpty then
                        match! LedgerService.reanchor service (caller keyed) record.Id moved with
                        | Error e -> refused <- Some e
                        | Ok _ -> ()

                    for anchor in lost do
                        let lostKey =
                            match anchor with
                            | Anchor.CodeSpan(_, span, _) -> keyed + "/lost/" + string span
                            | other -> keyed + "/lost/" + string other

                        match! LedgerService.loseAnchor service (caller lostKey) record.Id anchor with
                        | Error e -> refused <- Some e
                        | Ok _ -> ()

                    if not moved.IsEmpty || not lost.IsEmpty then
                        results.Add
                            {
                                Decision = record.Id
                                Path = file.Path
                                Moved = moved
                                Lost = lost
                                Refused = refused
                            }

                        do!
                            Trace.info
                                "ledger.anchors.followed"
                                [
                                    Attr.text "decision" record.Id.Value
                                    Attr.text "path" file.Path
                                    Attr.int "moved" moved.Length
                                    Attr.int "lost" lost.Length
                                ]

            return List.ofSeq results
        }

    /// Follows the anchors of the decisions visible here in files a change (`cause`: a turn's event, a git
    /// commit transition) made: a `Reanchor` of the spans of a decision in a file that moved, and a
    /// `LoseAnchor` of each one lost.
    let follow<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (visible: Scope -> bool)
        (cause: string)
        (files: ChangedFile list)
        : Eff<'R, AnchorsFollowed list> =
        followWith service visible (fun _ -> true) false cause files

    /// A turn runner that runs `after` once each turn's runner returns (run, or recovered after a
    /// restart: what a crash left undone is done then, and what was done is keyed), unless `mode` (the
    /// turn's `ledger.anchors.follow`) is `Off`. Its failures are traced and never fail the turn.
    let runner<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (mode: TurnContext<'R> -> Eff<'R, FollowMode>)
        (after: TurnContext<'R> -> Eff<'R, unit>)
        (inner: TurnRunner<'R>)
        : TurnRunner<'R> =
        let following (context: TurnContext<'R>) =
            eff {
                match! mode context with
                | FollowMode.Off -> ()
                | FollowMode.Turn -> do! after context
            }

        let safely (context: TurnContext<'R>) =
            eff {
                match! Eff.catch (following context) with
                | Ok() -> ()
                | Error e ->
                    do!
                        Trace.warning
                            "ledger.anchors.failed"
                            [
                                Attr.text "session" context.Turn.Session
                                Attr.text "error" (e.GetType().Name)
                            ]
            }

        {
            Run =
                fun context ->
                    eff {
                        let! result = inner.Run context
                        do! safely context
                        return result
                    }
            Recover =
                fun context ->
                    eff {
                        let! result = inner.Recover context
                        do! safely context
                        return result
                    }
        }
