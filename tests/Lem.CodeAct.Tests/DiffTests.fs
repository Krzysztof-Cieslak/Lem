/// Diffs and two-phase undo (T205b): what the agent changed from the step journal's snapshots, undo that
/// puts back only those files and only if the workspace is as previewed, and `lem.diff` end to end.
module Lem.CodeAct.Tests.DiffTests

open System
open System.IO
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Effects.Live
open Lem.Envd
open Lem.Envd.Live
open Lem.CodeAct
open Lem.CodeAct.Tests.Support

type private ScopeEnv =
    {
        Scope: Scope
    }

    interface IScope with
        member env.Scope = env.Scope

let private run (effect: Eff<ScopeEnv, 'T>) : 'T =
    (Eff.run { Scope = Scope.root } effect).GetAwaiter().GetResult()

/// A workspace with git snapshots in a fresh temporary directory.
let private workspace () =
    let root =
        Path.Combine(Path.GetTempPath(), "lem-diffs-" + Guid.NewGuid().ToString("N"))

    let workspace = Path.Combine(root, "ws")
    Directory.CreateDirectory workspace |> ignore

    let snapshots =
        GitSnapshots.create
            (LocalShell.create (LocalShell.defaultShell ()) workspace)
            LocalFs.write
            {
                Git = "git"
                GitDir = Path.Combine(root, "shadow.git")
                WorkTree = workspace
                Exclude = []
                Keep = 0
            }

    root, workspace, snapshots

let private ok (result: Result<'T, 'E>) : 'T =
    match result with
    | Ok value -> value
    | Error e -> failtest $"expected success, got {e}"

/// Records one call of a turn as the strategy journals it: its start with the snapshot before, and the
/// snapshot after when it changed the workspace.
let private call (snapshots: Snapshots) (turn: int) (index: int) (change: unit -> unit) : StepEvent list =
    let before = ok (run (fun env -> snapshots.Take "before" env.Scope.Cancellation))
    change ()
    let after = ok (run (fun env -> snapshots.Take "after" env.Scope.Cancellation))

    let ref': CallRef =
        {
            Turn = turn
            Step = 1
            Index = index
            Id = $"call-{turn}-{index}"
            Attempt = 1
        }

    [
        StepEvent.CallStarted
            {
                Call = ref'
                Tool = "cell"
                Cell = None
                Intent = None
                Fingerprint = ""
                Snapshot = Some before
            }
        if after.Tree <> before.Tree then
            StepEvent.CallChanged { Call = ref'; Snapshot = after }
    ]

let private paths (files: AgentFile list) =
    files |> List.map (fun f -> f.Path, f.Kind)

let private units =
    testList
        "undo"
        [
            test "a turn's net change runs from the earliest started call's snapshot to the last finished one's" {
                let snap (n: int) : SnapshotRef = { Commit = $"c{n}"; Tree = $"t{n}" }

                let ref' (index: int) : CallRef =
                    {
                        Turn = 1
                        Step = 1
                        Index = index
                        Id = $"call-{index}"
                        Attempt = 1
                    }

                let started (index: int) (before: int) =
                    StepEvent.CallStarted
                        {
                            Call = ref' index
                            Tool = "cell"
                            Cell = None
                            Intent = None
                            Fingerprint = ""
                            Snapshot = Some(snap before)
                        }

                let changed (index: int) (after: int) =
                    StepEvent.CallChanged
                        {
                            Call = ref' index
                            Snapshot = snap after
                        }

                // Calls 1 and 2 run at once: 2 finishes first, though 1 started first.
                let journal = [ started 1 0; started 2 1; changed 2 2; changed 1 3 ]
                Expect.equal (AgentChanges.net (Some 1) journal) (Some(snap 0, snap 3)) "earliest before, last after"

                Expect.equal
                    ((AgentChanges.spans (Some 1) journal).Head.Before)
                    (snap 1)
                    "the first to finish started later"

                Expect.isNone (AgentChanges.net (Some 2) journal) "no change in another turn"
                Expect.isNone (AgentChanges.net (Some 1) [ started 1 0 ]) "no change"
            }

            test "undo puts back only the files the agent changed" {
                let root, ws, s = workspace ()

                try
                    let at name = Path.Combine(ws, name)
                    File.WriteAllText(at "a.txt", "a1")
                    File.WriteAllText(at "c.txt", "c1")
                    File.WriteAllText(at "gone.txt", "g")

                    let journal =
                        call s 1 1 (fun () ->
                            File.WriteAllText(at "a.txt", "a2")
                            File.WriteAllText(at "b.txt", "b")
                            File.Delete(at "gone.txt"))
                        // A person changes c.txt between calls: not the agent's.
                        @ (File.WriteAllText(at "c.txt", "c2")
                           call s 1 2 ignore)

                    let spans = AgentChanges.spans None journal
                    Expect.equal spans.Length 1 "one call changed the workspace"

                    let preview = ok (run (Undo.preview s (Some 1) journal))

                    Expect.equal
                        (paths preview.Revert)
                        [
                            "a.txt", ChangeKind.Modified
                            "b.txt", ChangeKind.Added
                            "gone.txt", ChangeKind.Deleted
                        ]
                        "the agent's files, with what it did"

                    Expect.isEmpty preview.Kept "nothing changed since"
                    Expect.stringContains preview.Patch "-a2" "the patch takes the agent's text out"
                    Expect.stringContains preview.Patch "+a1" "and puts the earlier text back"
                    Expect.isFalse (preview.Patch.Contains "c.txt") "the person's change is not in it"

                    let applied = ok (run (Undo.apply s (Some 1) preview.Now.Tree journal))
                    Expect.equal (paths applied.Revert) (paths preview.Revert) "what was previewed"
                    Expect.equal (File.ReadAllText(at "a.txt")) "a1" "a.txt as before the agent"
                    Expect.isFalse (File.Exists(at "b.txt")) "the file the agent added is gone"
                    Expect.equal (File.ReadAllText(at "gone.txt")) "g" "the file it deleted is back"
                    Expect.equal (File.ReadAllText(at "c.txt")) "c2" "the person's change stays"

                    match run (Undo.preview s (Some 1) journal) with
                    | Error UndoError.Nothing -> ()
                    | other -> failtest $"undone twice: {other}"
                finally
                    try
                        Directory.Delete(root, true)
                    with _ ->
                        ()
            }

            test "files changed since are kept, and undo refuses a workspace that moved since its preview" {
                // The preview of turn 1 has nothing to revert: a.txt changed by a person, b.txt by turn 2.
                let root2, ws2, s2 = workspace ()

                try
                    let at name = Path.Combine(ws2, name)
                    File.WriteAllText(at "a.txt", "a1")

                    let first =
                        call s2 1 1 (fun () ->
                            File.WriteAllText(at "a.txt", "a2")
                            File.WriteAllText(at "b.txt", "b"))

                    let second = call s2 2 1 (fun () -> File.WriteAllText(at "b.txt", "b2"))
                    let journal = first @ second
                    File.WriteAllText(at "a.txt", "a3")

                    match run (Undo.preview s2 (Some 1) journal) with
                    | Error UndoError.Nothing -> ()
                    | other -> failtest $"turn 1: {other}"

                    // Every turn: b.txt goes back (to before turn 1: absent), a.txt is kept.
                    let preview = ok (run (Undo.preview s2 None journal))
                    Expect.equal (paths preview.Revert) [ "b.txt", ChangeKind.Added ] "b.txt goes"
                    Expect.equal (paths preview.Kept) [ "a.txt", ChangeKind.Modified ] "a.txt changed since"

                    // The workspace moves after the preview: the second phase refuses.
                    File.WriteAllText(at "d.txt", "d")

                    match run (Undo.apply s2 None preview.Now.Tree journal) with
                    | Error(UndoError.Moved _) -> ()
                    | other -> failtest $"moved: {other}"

                    Expect.equal (File.ReadAllText(at "b.txt")) "b2" "nothing was put back"

                    let again = ok (run (Undo.preview s2 None journal))
                    let applied = ok (run (Undo.apply s2 None again.Now.Tree journal))
                    Expect.equal (paths applied.Revert) [ "b.txt", ChangeKind.Added ] "b.txt went"
                    Expect.isFalse (File.Exists(at "b.txt")) "b.txt is gone"
                    Expect.equal (File.ReadAllText(at "a.txt")) "a3" "the person's a.txt stays"
                    Expect.equal (File.ReadAllText(at "d.txt")) "d" "and so does d.txt"
                finally
                    try
                        Directory.Delete(root2, true)
                    with _ ->
                        ()
            }

            test "a file the agent changed back is not its change" {
                let root, ws, s = workspace ()

                try
                    let at name = Path.Combine(ws, name)
                    File.WriteAllText(at "a.txt", "a1")
                    let first = call s 1 1 (fun () -> File.WriteAllText(at "a.txt", "a2"))
                    let second = call s 1 2 (fun () -> File.WriteAllText(at "a.txt", "a1"))

                    let files =
                        ok (run (AgentChanges.files s (AgentChanges.spans (Some 1) (first @ second))))

                    Expect.isEmpty files "no net change"
                finally
                    try
                        Directory.Delete(root, true)
                    with _ ->
                        ()
            }

            test "the diff's base is the first snapshot of the latest turn, or of the session" {
                let snapshot (n: int) : SnapshotRef = { Commit = $"c{n}"; Tree = $"t{n}" }

                let started (turn: int) (index: int) (snapshot: SnapshotRef option) =
                    StepEvent.CallStarted
                        {
                            Call =
                                {
                                    Turn = turn
                                    Step = 1
                                    Index = index
                                    Id = "x"
                                    Attempt = 1
                                }
                            Tool = "cell"
                            Cell = None
                            Intent = None
                            Fingerprint = ""
                            Snapshot = snapshot
                        }

                let journal =
                    [
                        started 1 1 (Some(snapshot 1))
                        started 1 2 (Some(snapshot 2))
                        started 2 1 None
                        started 2 2 (Some(snapshot 3))
                    ]

                Expect.equal (DiffBindings.baseOf "turn" journal) (Some(snapshot 3)) "the running turn's first"
                Expect.equal (DiffBindings.baseOf "session" journal) (Some(snapshot 1)) "the session's first"
                Expect.isNone (DiffBindings.baseOf "turn" []) "nothing recorded"
            }
        ]

[<Tests>]
let tests =
    testList
        "diffs and undo"
        [
            units

            testTask "lem.diff shows what changed since the turn began, without excluded files" {
                do!
                    within
                        "diff-binding"
                        [ "codeact.journal.snapshots", Json.Bool true ]
                        (fun f ->
                            task {
                                f.Model.AddAll
                                    [
                                        Say.cell (
                                            "// intent: write and diff\n"
                                            + "call w = fs.write [\"a.txt\", \"one\\n\"]\n"
                                            + "call d = diff []\nd"
                                        )
                                        Say.finish "Written"
                                    ]

                                do! start f "s1"
                                do! prompt f "s1" "p1" "Write a file"
                                let! ending = ended f "s1" 1
                                completed ending |> ignore

                                match receipts f "s1" with
                                | first :: _ ->
                                    Expect.stringContains (text first) "a.txt" "the diff names the file"
                                    Expect.stringContains (text first) "+one" "and shows its text"
                                | other -> failtest $"receipts: {other}"

                                do! expectReplays f "s1"
                            })
                        ()
            }
        ]
