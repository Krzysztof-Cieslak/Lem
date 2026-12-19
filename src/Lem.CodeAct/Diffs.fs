namespace Lem.CodeAct

open System
open System.Collections.Generic
open Lem.Contracts
open Lem.Effects
open Lem.Envd
open Lem.Interpreters
open Lem.Kernel
open Lem.Machines.Host
open Lem.Models

/// A call that changed the workspace (T205b): the snapshots before and after it, from the step journal
/// (`CallStarted.Snapshot` and `CallChanged`).
type ChangeSpan =
    {
        Call: CallRef
        Before: SnapshotRef
        After: SnapshotRef
    }

    override this.ToString() =
        $"{this.Call}: tree {this.Before.Tree} -> {this.After.Tree}"

/// A file the agent changed: what it did to it, from the snapshot before its first change to the one
/// after its last.
type AgentFile =
    {
        Path: string
        Kind: ChangeKind
        /// The workspace before the agent's first change of the file.
        Before: SnapshotRef
        /// The workspace after its last.
        After: SnapshotRef
    }

    override this.ToString() = $"{this.Path} ({this.Kind})"

/// What undoing the agent's changes would do: the first phase of two-phase undo (spec §5, T205b).
type UndoPreview =
    {
        /// The turn whose changes it undoes; every turn's when absent.
        Turn: int option
        /// The workspace when previewed: the second phase applies only if it is still this.
        Now: SnapshotRef
        /// The files undo puts back as they were before the agent changed them.
        Revert: AgentFile list
        /// The files the agent changed that changed again since (a person, or a later turn): left alone.
        Kept: AgentFile list
        /// What undo changes, as a unified diff from the workspace now to what it puts back.
        Patch: string
    }

    override this.ToString() =
        $"undo preview: {this.Revert.Length} to revert, {this.Kept.Length} kept"

/// Why undo cannot go on.
[<RequireQualifiedAccess>]
type UndoError =
    /// The snapshots failed (unavailable, or one was pruned: retention keeps only the latest).
    | Snapshots of SnapshotError
    /// Nothing the agent changed is left to put back.
    | Nothing
    /// The workspace changed since the preview (it is now this): preview again.
    | Moved of now: SnapshotRef

    override this.ToString() =
        match this with
        | Snapshots e -> string e
        | Nothing -> "nothing the agent changed is left to undo"
        | Moved _ -> "the workspace changed since the preview: preview the undo again"

/// What the agent changed (T205b): from the step journal's snapshots before and after each call that
/// changed the workspace, so changes a person made between calls and turns are not the agent's.
[<RequireQualifiedAccess>]
module AgentChanges =
    let private key (call: CallRef) =
        call.Turn, call.Step, call.Index, call.Attempt

    /// The calls of a turn (of every turn with `None`) that changed the workspace, in order.
    let spans (turn: int option) (journal: StepEvent seq) : ChangeSpan list =
        let started = Dictionary<int * int * int * int, SnapshotRef>()

        [
            for event in journal do
                match event with
                | StepEvent.CallStarted s ->
                    match s.Snapshot with
                    | Some snapshot -> started[key s.Call] <- snapshot
                    | None -> ()
                | StepEvent.CallChanged c when turn |> Option.forall (fun t -> t = c.Call.Turn) ->
                    match started.TryGetValue(key c.Call) with
                    | true, before ->
                        yield
                            {
                                Call = c.Call
                                Before = before
                                After = c.Snapshot
                            }
                    | _ -> ()
                | _ -> ()
        ]

    /// A turn's net change (of every turn with `None`): from the snapshot before the changing call that
    /// started first to the snapshot after the one that finished last; calls of a cell may run at once,
    /// so the first to finish need not be the first to start. `None` when no call changed the workspace.
    let net (turn: int option) (journal: StepEvent list) : (SnapshotRef * SnapshotRef) option =
        match spans turn journal with
        | [] -> None
        | changed ->
            let started = Dictionary<int * int * int * int, int>()

            journal
            |> List.iteri (fun position event ->
                match event with
                | StepEvent.CallStarted s when not (started.ContainsKey(key s.Call)) -> started[key s.Call] <- position
                | _ -> ())

            let first =
                changed
                |> List.minBy (fun span ->
                    match started.TryGetValue(key span.Call) with
                    | true, position -> position
                    | _ -> Int32.MaxValue)

            Some(first.Before, (List.last changed).After)

    /// The files two snapshots differ in (none for equal trees, without asking git).
    let diff
        (snapshots: Snapshots)
        (from: SnapshotRef)
        (until: SnapshotRef)
        : Eff<'E, Result<FileChange list, SnapshotError>> when 'E :> IScope =
        if from.Tree = until.Tree then
            Eff.ret (Ok [])
        else
            fun env -> snapshots.Diff from until env.Scope.Cancellation

    /// The files the spans changed, in path order: each from the snapshot before its first change to the
    /// one after its last, with what that did to it. Files the agent put back as they were are left out.
    let files
        (snapshots: Snapshots)
        (spans: ChangeSpan list)
        : Eff<'E, Result<AgentFile list, SnapshotError>> when 'E :> IScope =
        effResult {
            let first = Dictionary<string, SnapshotRef>()
            let last = Dictionary<string, SnapshotRef>()
            let order = ResizeArray<string>()

            for span in spans do
                let! changes = diff snapshots span.Before span.After

                for change in changes do
                    if not (first.ContainsKey change.Path) then
                        first[change.Path] <- span.Before
                        order.Add change.Path

                    last[change.Path] <- span.After

            let groups =
                order |> List.ofSeq |> List.groupBy (fun path -> first[path], last[path])

            let files = ResizeArray<AgentFile>()

            for (before, after), paths in groups do
                let! net = diff snapshots before after
                let kinds = net |> List.map (fun c -> c.Path, c.Kind) |> Map.ofList

                for path in paths do
                    match kinds.TryFind path with
                    | Some kind ->
                        files.Add
                            {
                                Path = path
                                Kind = kind
                                Before = before
                                After = after
                            }
                    | None -> ()

            return
                files
                |> Seq.sortWith (fun a b -> String.CompareOrdinal(a.Path, b.Path))
                |> List.ofSeq
        }

    /// A unified diff of some paths between two snapshots (empty for none: git's patch of no paths is of
    /// everything).
    let patch
        (snapshots: Snapshots)
        (from: SnapshotRef)
        (until: SnapshotRef)
        (paths: string list)
        : Eff<'E, Result<string, SnapshotError>> when 'E :> IScope =
        match paths with
        | [] -> Eff.ret (Ok "")
        | paths -> fun env -> snapshots.Patch from until (Some paths) env.Scope.Cancellation

/// Two-phase undo of the agent's changes (spec §5, T205b): a preview says which files go back and
/// which stay (changed again since), then undo puts back only those, only if the workspace is still
/// as previewed. Only what the agent changed goes back, each file as it was before the agent's first
/// change of it.
[<RequireQualifiedAccess>]
module Undo =
    let private take
        (snapshots: Snapshots)
        (message: string)
        : Eff<'E, Result<SnapshotRef, SnapshotError>> when 'E :> IScope =
        fun env -> snapshots.Take message env.Scope.Cancellation

    let private paths (files: AgentFile list) = files |> List.map (fun f -> f.Path)

    /// The files to revert and to keep, and the patch, against the workspace now.
    let private classify
        (snapshots: Snapshots)
        (files: AgentFile list)
        (now: SnapshotRef)
        : Eff<'E, Result<AgentFile list * AgentFile list * string, SnapshotError>> when 'E :> IScope =
        effResult {
            // Files changed since the agent's last change of them.
            let moved = HashSet<string>()

            for after, group in files |> List.groupBy (fun f -> f.After) do
                let! changes = AgentChanges.diff snapshots after now
                let mine = group |> paths |> HashSet

                for change in changes do
                    if mine.Contains change.Path then
                        moved.Add change.Path |> ignore

            // Of those, the files already as they were before the agent (undone).
            let undone = HashSet<string>()

            for before, group in
                files
                |> List.filter (fun f -> moved.Contains f.Path)
                |> List.groupBy (fun f -> f.Before) do
                let! changes = AgentChanges.diff snapshots before now
                let differ = changes |> List.map (fun c -> c.Path) |> HashSet

                for file in group do
                    if not (differ.Contains file.Path) then
                        undone.Add file.Path |> ignore

            let revert = files |> List.filter (fun f -> not (moved.Contains f.Path))

            let kept =
                files
                |> List.filter (fun f -> moved.Contains f.Path && not (undone.Contains f.Path))

            let patches = ResizeArray<string>()

            for before, group in revert |> List.groupBy (fun f -> f.Before) do
                let! patch = AgentChanges.patch snapshots now before (paths group)
                patches.Add patch

            return revert, kept, String.concat "" patches
        }

    /// The first phase: what undoing a turn's changes (every turn's with `None`) would do, from the
    /// session's step journal and the workspace now.
    let preview
        (snapshots: Snapshots)
        (turn: int option)
        (journal: StepEvent seq)
        : Eff<'E, Result<UndoPreview, UndoError>> when 'E :> IScope =
        eff {
            match! AgentChanges.files snapshots (AgentChanges.spans turn journal) with
            | Error e -> return Error(UndoError.Snapshots e)
            | Ok [] -> return Error UndoError.Nothing
            | Ok files ->
                match! take snapshots "undo preview" with
                | Error e -> return Error(UndoError.Snapshots e)
                | Ok now ->
                    match! classify snapshots files now with
                    | Error e -> return Error(UndoError.Snapshots e)
                    | Ok([], _, _) -> return Error UndoError.Nothing
                    | Ok(revert, kept, patch) ->
                        return
                            Ok
                                {
                                    Turn = turn
                                    Now = now
                                    Revert = revert
                                    Kept = kept
                                    Patch = patch
                                }
        }

    /// The second phase: previews again and, if the workspace is still the tree the person previewed
    /// (`expected`), puts the files back; what it put back.
    let apply
        (snapshots: Snapshots)
        (turn: int option)
        (expected: string)
        (journal: StepEvent seq)
        : Eff<'E, Result<UndoPreview, UndoError>> when 'E :> IScope =
        eff {
            match! preview snapshots turn journal with
            | Error e -> return Error e
            | Ok preview when preview.Now.Tree <> expected -> return Error(UndoError.Moved preview.Now)
            | Ok preview ->
                let mutable failed = None

                for before, group in preview.Revert |> List.groupBy (fun f -> f.Before) do
                    if failed.IsNone then
                        let! restored =
                            fun (env: 'E) -> snapshots.Restore before (Some(paths group)) env.Scope.Cancellation

                        match restored with
                        | Ok() -> ()
                        | Error e -> failed <- Some e

                match failed with
                | Some e -> return Error(UndoError.Snapshots e)
                | None ->
                    // The workspace as undo left it, so later snapshots compare against it.
                    let! _ = take snapshots "undo"
                    return Ok preview
        }

/// What `lem.diff` gives the model.
type WorkspaceDiff =
    {
        /// What it compares against: `turn` or `session`.
        Since: string
        /// The files that differ, in path order (files content exclusions cover are left out).
        Files: FileChange list
        /// A unified diff of them (git's format).
        Patch: string
    }

    override this.ToString() =
        $"diff since {this.Since}: {this.Files.Length} files"

/// The `diff` binding of the host bridge (T205b): what changed in the workspace since this turn (or this
/// session) began, from the snapshots.
[<RequireQualifiedAccess>]
module DiffBindings =
    type DiffOptions =
        {
            Since: string option
            Paths: string list option
        }

    let private options: Codec<DiffOptions> =
        Codec.record {
            let! since =
                Codec.optionalField
                    "since"
                    (fun (o: DiffOptions) -> o.Since)
                    (Codec.enum [ "turn", "turn"; "session", "session" ]
                     |> Codec.describe
                         "What to compare with: the workspace when this turn began (the default), or when this session's first action began.")

            and! paths =
                Codec.optionalField
                    "paths"
                    (fun o -> o.Paths)
                    (Codec.list Codec.string
                     |> Codec.describe "Only these files or directories (relative to the workspace, with /).")

            return { Since = since; Paths = paths }
        }
        |> Codec.named "DiffOptions"

    let workspaceDiff: Codec<WorkspaceDiff> =
        Codec.record {
            let! since = Codec.field "since" (fun (d: WorkspaceDiff) -> d.Since) Codec.string
            and! files = Codec.field "files" (fun d -> d.Files) (Codec.list EnvCodecs.fileChange)
            and! patch = Codec.field "patch" (fun d -> d.Patch) Codec.string

            return
                {
                    Since = since
                    Files = files
                    Patch = patch
                }
        }
        |> Codec.describe "What changed in the workspace: the files and a unified diff of them."
        |> Codec.named "WorkspaceDiff"

    /// The group's description, for the bridge's declarations.
    let groups: (string * string) list = []

    /// The snapshot a diff since `since` compares with: before the first recorded call of the latest
    /// turn in the journal (the running one), or of the session.
    let baseOf (since: string) (journal: StepEvent list) : SnapshotRef option =
        let started =
            journal
            |> List.choose (fun e ->
                match e with
                | StepEvent.CallStarted s -> Some s
                | _ -> None)

        let within =
            match since, List.tryLast started with
            | "session", _ -> started
            | _, Some last -> started |> List.filter (fun s -> s.Call.Turn = last.Call.Turn)
            | _, None -> []

        within |> List.tryPick (fun s -> s.Snapshot)

    let private under (paths: string list) (path: string) =
        paths
        |> List.exists (fun p ->
            let p = p.Trim('/')

            p = ""
            || p = "."
            || path = p
            || path.StartsWith(p + "/", StringComparison.Ordinal))

    let private failed (code: string) (message: string) =
        HostCallError.Failed(code, message, None)

    /// `diff(options?)`: what changed in the workspace since this turn (or session) began.
    let diff<'K when 'K :> IScope>
        (snapshots: unit -> Snapshots option)
        (load: Eff<'K, Recorded<StepEvent> list>)
        (exclusions: Exclusions)
        : HostBinding<'K> =
        HostBinding.create1
            "diff"
            "What changed in the workspace since this turn began (or since this session's first action, with since: \"session\"), by you or anyone: the files and a unified diff of them, from the workspace's snapshots. Files content exclusions keep from you are left out."
            (Arg.optional "options" "" options)
            workspaceDiff
            (fun options ->
                eff {
                    let since = options |> Option.bind (fun o -> o.Since) |> Option.defaultValue "turn"

                    let only = options |> Option.bind (fun o -> o.Paths)

                    match snapshots () with
                    | None -> return Error(failed "unavailable" "this environment has no workspace snapshots")
                    | Some snapshots ->
                        let! journal = load

                        match baseOf since (journal |> List.map (fun r -> r.Event)) with
                        | None ->
                            return
                                Error(
                                    failed
                                        "unavailable"
                                        "no snapshot of the workspace was recorded for it (codeact.journal.snapshots)"
                                )
                        | Some before ->
                            let! now = fun (env: 'K) -> snapshots.Take "diff" env.Scope.Cancellation

                            match now with
                            | Error e -> return Error(failed "snapshots" (string e))
                            | Ok now ->
                                match! AgentChanges.diff snapshots before now with
                                | Error e -> return Error(failed "snapshots" (string e))
                                | Ok changes ->
                                    let files =
                                        changes
                                        |> List.filter (fun c ->
                                            not (Exclusions.excludes exclusions c.Path)
                                            && only |> Option.forall (fun only -> under only c.Path))
                                        |> List.sortWith (fun a b -> String.CompareOrdinal(a.Path, b.Path))

                                    match!
                                        AgentChanges.patch snapshots before now (files |> List.map (fun f -> f.Path))
                                    with
                                    | Error e -> return Error(failed "snapshots" (string e))
                                    | Ok patch ->
                                        return
                                            Ok
                                                {
                                                    Since = since
                                                    Files = files
                                                    Patch = patch
                                                }
                })
