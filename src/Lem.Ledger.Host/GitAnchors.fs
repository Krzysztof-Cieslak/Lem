namespace Lem.Ledger.Host

open System.Threading
open System.Threading.Tasks
open Lem.Effects
open Lem.Ledger

/// The workspace's git as the host runs it (`LedgerGitFiles.gitTree`, Lem.Host), for following decisions'
/// code spans over commit transitions (T302h): Lem.Ledger.Host never runs git itself. Paths are relative to
/// the workspace, with `/`.
type GitTree =
    {
        /// The commit HEAD names; `None` before the first commit or outside a repository.
        Head: CancellationToken -> Task<string option>
        /// Whether the first commit is the second or one of its ancestors.
        IsAncestor: string -> string -> CancellationToken -> Task<bool>
        /// Which of the paths differ between two commits (renames are a deletion and an addition); `None` when
        /// git cannot compare them (a commit no longer in the repository).
        Changed: string -> string -> string list -> CancellationToken -> Task<string list option>
        /// A file's text at a commit; `None` when it is absent there.
        Show: string -> string -> CancellationToken -> Task<string option>
        /// A file's text in the working tree; `None` when it is absent.
        Read: string -> CancellationToken -> Task<string option>
        /// The commit in HEAD's history that added an event's file of the git store; `None` when none did.
        AddedIn: DecisionId -> EventHash -> CancellationToken -> Task<string option>
    }

    override _.ToString() = "GitTree"

/// Whether code spans follow commit transitions (`ledger.anchors.git`, T302h).
[<RequireQualifiedAccess>]
type GitFollow =
    /// At each sync of the git store whose fingerprint changed: pulls, merges, commits and checkouts.
    | Follow
    /// Never: only turns' ends (`ledger.anchors.follow`) and the lazy checks.
    | Off

    override this.ToString() =
        match this with
        | Follow -> "follow"
        | Off -> "off"

/// What the git importer needs to follow code spans over git (T302h): the workspace's git, the workspace's key
/// in the git-anchors stream (sha256 of its absolute path) and whether to follow (`ledger.anchors.git`).
type GitAnchoring =
    {
        Tree: GitTree
        Workspace: string
        Mode: GitFollow
    }

    override this.ToString() =
        "GitAnchoring(" + this.Workspace + ", " + string this.Mode + ")"

/// Follows the code spans of the repository's decisions over git commit transitions (T302h; spec §12.4, D8-D10):
/// when the workspace's HEAD moved from the commit its spans were last followed to (the baseline, in the
/// git-anchors stream) the files that changed between the two commits are followed from the baseline's text to
/// the working tree's, as the anchoring reactor (`Anchoring.caller`) with the cause `git/<from>..<to>`, then the
/// baseline moves. A move to a commit that does not descend from the baseline (a checkout, a reset, a rebase)
/// only moves spans and never loses one (G1); decisions an import brought are followed from the commit that
/// added them (`followImported`). Only the open and settled decisions of the repository (by its portable id or
/// an alias) are followed: session decisions stay with the turns' ends and the lazy checks.
[<RequireQualifiedAccess>]
module GitAnchors =
    let private call<'R, 'T when 'R :> IScope> (f: CancellationToken -> Task<'T>) : Eff<'R, 'T> =
        fun env -> f env.Scope.Cancellation

    /// Whether a scope is the repository's (`repo`, its portable id, or an id aliased to it): the decisions
    /// git following moves.
    let visible (store: WorkingStore) (repo: string) (scope: Scope) : bool =
        match scope with
        | Scope.Repo r -> (store.Projection.Aliases |> Map.tryFind r.Repo |> Option.defaultValue r.Repo) = repo
        | Scope.Session _ -> false

    let private live (record: DecisionRecord) =
        record.Status = DecisionStatus.Open || record.Status = DecisionStatus.Settled

    /// The paths of a decision's code spans that are not lost.
    let private pathsOf (record: DecisionRecord) : string list =
        record.Anchors
        |> List.choose (fun anchor ->
            match anchor with
            | Anchor.CodeSpan(path, _, _) when not (List.contains anchor record.Lost) -> Some path
            | _ -> None)
        |> List.distinct

    /// The paths that the open and settled decisions visible here have code spans (not lost) in.
    let private anchoredPaths<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (visible: Scope -> bool)
        : string list =
        LedgerService.anchored service
        |> List.filter (fun record -> live record && visible record.Scope)
        |> List.collect pathsOf
        |> List.distinct
        |> List.sort

    /// Each path's text at a commit and in the working tree.
    let private filesFrom<'R when 'R :> IScope>
        (tree: GitTree)
        (commit: string)
        (paths: string list)
        : Eff<'R, ChangedFile list> =
        eff {
            let files = ResizeArray<ChangedFile>()

            for path in paths do
                let! before = call (tree.Show commit path)
                let! after = call (tree.Read path)

                files.Add
                    {
                        Path = path
                        Before = before
                        After = after
                    }

            return List.ofSeq files
        }

    let private traced<'R when 'R :> ITrace and 'R :> IScope>
        (from: string)
        (head: string)
        (files: ChangedFile list)
        (followed: AnchorsFollowed list)
        : Eff<'R, unit> =
        Trace.info
            "ledger.anchors.git"
            [
                Attr.text "from" from
                Attr.text "to" head
                Attr.int "files" (int64 files.Length)
                Attr.int "decisions" (int64 (followed |> List.map _.Decision |> List.distinct |> List.length))
            ]

    /// Follows the code spans of the decisions visible here, but those in `skip`, from the workspace's
    /// baseline to its HEAD now: the first time (no baseline) HEAD becomes the baseline and nothing is followed;
    /// while no decision has a code span that is not lost, the baseline only moves to HEAD (so the first
    /// commit after a decision is anchored is followed from where it was anchored); then, whenever HEAD is
    /// another commit, the files anchored to that changed between the two are followed
    /// (`Anchoring.followWith`, moves only unless HEAD descends from the baseline, G1) with the cause
    /// `git/<baseline>..<head>` (`GitAnchored.cause`), and HEAD becomes the baseline. A crash before that
    /// record follows the same transition again with the same keys: nothing is sent twice. A baseline git no
    /// longer knows (a rewritten history) is replaced by HEAD, nothing followed.
    let internal followHeadExcept<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (visible: Scope -> bool)
        (skip: Set<DecisionId>)
        (tree: GitTree)
        (workspace: string)
        : Eff<'R, AnchorsFollowed list> =
        eff {
            match! call tree.Head with
            | None -> return []
            | Some head ->
                match WorkingStore.anchoredAt service.Store workspace with
                | None ->
                    do! WorkingStore.recordAnchoredAt service.Store workspace None head
                    return []
                | Some from when from = head -> return []
                | Some from when not (Anchoring.anyAnchored service visible) ->
                    do! WorkingStore.recordAnchoredAt service.Store workspace (Some from) head
                    return []
                | Some from ->
                    match! call (tree.Changed from head (anchoredPaths service visible)) with
                    | None ->
                        do!
                            Trace.warning
                                "ledger.anchors.unavailable"
                                [ Attr.text "from" from; Attr.text "to" head; Attr.text "reason" "no diff" ]

                        do! WorkingStore.recordAnchoredAt service.Store workspace None head
                        return []
                    | Some changed ->
                        let! forward = call (tree.IsAncestor from head)
                        let times = service.Store.Transitions(workspace, from, head)
                        let cause = GitAnchored.cause from head times
                        let! files = filesFrom tree from (Anchoring.anchored service visible changed)

                        let! followed =
                            Anchoring.followWith
                                service
                                visible
                                (fun record -> not (skip.Contains record.Id))
                                (not forward)
                                cause
                                files

                        do! traced from head files followed
                        do! WorkingStore.recordAnchoredAt service.Store workspace (Some from) head
                        return followed
        }

    /// `followHeadExcept` for every decision visible here.
    let followHead<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (visible: Scope -> bool)
        (tree: GitTree)
        (workspace: string)
        : Eff<'R, AnchorsFollowed list> =
        followHeadExcept service visible Set.empty tree workspace

    /// `followImported`, and the decisions it followed (those a commit of HEAD's history added).
    let internal followImportedWith<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (visible: Scope -> bool)
        (tree: GitTree)
        (imported: Map<DecisionId, EventHash list>)
        : Eff<'R, Set<DecisionId> * AnchorsFollowed list> =
        eff {
            let results = ResizeArray<AnchorsFollowed>()
            let mutable handled = Set.empty

            for KeyValue(decision, hashes) in imported do
                match
                    List.tryLast hashes, service.Store.Projection.Decisions.TryFind decision |> Option.map _.Record
                with
                | Some newest, Some record when live record && visible record.Scope && not (pathsOf record).IsEmpty ->
                    match! call (tree.AddedIn decision newest) with
                    | None -> ()
                    | Some commit ->
                        match! call tree.Head with
                        | None -> ()
                        | Some head ->
                            match! call (tree.Changed commit head (pathsOf record)) with
                            | None -> ()
                            | Some changed ->
                                handled <- handled.Add decision
                                let! files = filesFrom tree commit changed

                                let! followed =
                                    Anchoring.followWith
                                        service
                                        visible
                                        (fun r -> r.Id = decision)
                                        false
                                        ("git/import/" + newest.Value)
                                        files

                                do! traced commit head files followed
                                results.AddRange followed
                | _ -> ()

            return handled, List.ofSeq results
        }

    /// Follows the code spans of the decisions an import brought (`GitImport.Imported`: the events each gained)
    /// from the commit that added the newest of them (`GitTree.AddedIn`), where the clone that wrote them had
    /// its code, to the working tree, with the cause `git/import/<hash>`: so a decision settled in another
    /// clone lines up with this clone's code. Decisions whose events no commit of HEAD's history added yet are
    /// left alone.
    let followImported<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (visible: Scope -> bool)
        (tree: GitTree)
        (imported: Map<DecisionId, EventHash list>)
        : Eff<'R, AnchorsFollowed list> =
        followImportedWith service visible tree imported |> Eff.map snd

    /// What the git importer runs after each import (T302h): `followImported`, then `followHead` for the other
    /// decisions (those `followImported` followed have spans in the coordinates of the commit that added them,
    /// not the baseline's), unless the mode is `Off`. A defect (git or the store failing) is traced as
    /// `ledger.anchors.failed`; it never fails the import, and the baseline does not move, so the next change of
    /// the fingerprint follows again.
    let afterImport<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (repo: string)
        (anchoring: GitAnchoring)
        (imported: Map<DecisionId, EventHash list>)
        : Eff<'R, unit> =
        match anchoring.Mode with
        | GitFollow.Off -> Eff.ret ()
        | GitFollow.Follow ->
            let visible = visible service.Store repo

            eff {
                let following =
                    eff {
                        let! handled, _ = followImportedWith service visible anchoring.Tree imported
                        let! _ = followHeadExcept service visible handled anchoring.Tree anchoring.Workspace
                        return ()
                    }

                match! Eff.catch following with
                | Ok() -> ()
                | Error e ->
                    let! env = Eff.ask<'R>

                    if env.Scope.Cancellation.IsCancellationRequested then
                        return raise e

                    do!
                        Trace.warning
                            "ledger.anchors.failed"
                            [
                                Attr.text "cause" "git"
                                Attr.text "error" (e.GetType().Name + ": " + e.Message)
                            ]
            }
