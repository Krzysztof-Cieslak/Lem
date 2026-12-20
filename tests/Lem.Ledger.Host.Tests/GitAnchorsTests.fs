/// Code spans followed over git commit transitions (T302h): pulls, merges and commits made outside lem move
/// or lose the repository's decisions' spans once per transition, across a crash; branch switches only move
/// them (G1); decisions an import brought are followed from the commit that added them.
module Lem.Ledger.Host.Tests.GitAnchorsTests

open System
open System.IO
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

let private text (lines: string list) =
    lines |> List.map (fun l -> l + "\n") |> String.concat ""

let private before = [ for i in 1..10 -> "let line" + string i + " = " + string i ]

let private span: Span = { Start = 4; End = 6 }

let private digest = Anchors.spanDigest (text before.[3..5])

let private path = "src/retry.fs"

let private anchor = Anchor.CodeSpan(path, span, digest)

let private workspace = "sha256:" + String.replicate 64 "e"

/// A repository's commits as a fake `GitTree`: each commit's files and parents, HEAD and the working tree.
type private FakeGit() =
    let mutable commits: Map<string, Map<string, string> * string list> = Map.empty
    let mutable head: string option = None
    let mutable working: Map<string, string> = Map.empty
    let mutable added: Map<EventHash, string> = Map.empty

    /// Commits files on parents and checks the commit out (HEAD and the working tree).
    member this.Commit(id: string, parents: string list, files: (string * string list) list) =
        commits <- commits.Add(id, (files |> List.map (fun (p, lines) -> p, text lines) |> Map.ofList, parents))
        this.Checkout id

    member _.Checkout(id: string) =
        head <- Some id
        working <- fst commits[id]

    member _.Edit(p: string, lines: string list) = working <- working.Add(p, text lines)

    member _.Added(hash: EventHash, commit: string) = added <- added.Add(hash, commit)

    member _.Tree: GitTree =
        let ancestors (id: string) =
            let mutable seen = Set.empty
            let mutable pending = [ id ]

            while not pending.IsEmpty do
                let next = pending.Head
                pending <- pending.Tail

                if not (seen.Contains next) then
                    seen <- seen.Add next
                    pending <- (commits.TryFind next |> Option.map snd |> Option.defaultValue []) @ pending

            seen

        {
            Head = fun _ -> Task.FromResult head
            IsAncestor = fun a b _ -> Task.FromResult((ancestors b).Contains a)
            Changed =
                fun a b paths _ ->
                    match commits.TryFind a, commits.TryFind b with
                    | Some(fa, _), Some(fb, _) ->
                        Task.FromResult(Some(paths |> List.filter (fun p -> fa.TryFind p <> fb.TryFind p)))
                    | _ -> Task.FromResult None
            Show =
                fun commit p _ ->
                    Task.FromResult(commits.TryFind commit |> Option.bind (fun (files, _) -> files.TryFind p))
            Read = fun p _ -> Task.FromResult(working.TryFind p)
            AddedIn = fun _ hash _ -> Task.FromResult(added.TryFind hash)
        }

    override _.ToString() = "FakeGit"

let private repo = "r1"

let private followHead (h: Harness) (git: FakeGit) =
    h.Run(GitAnchors.followHead h.Service (GitAnchors.visible h.Store repo) git.Tree workspace)

let private anchoring (git: FakeGit) (mode: GitFollow) : GitAnchoring =
    {
        Tree = git.Tree
        Workspace = workspace
        Mode = mode
    }

/// The decision's anchor events and their keys.
let private anchorEvents (h: Harness) (id: DecisionId) =
    h.Log.Events(LedgerMachine.stream storeId id)
    |> List.choose (fun recorded ->
        match EventSchema.decode LedgerMachine.schema recorded.Event with
        | Ok stored ->
            match stored.Event with
            | DecisionEvent.Reanchored _
            | DecisionEvent.AnchorLost _ -> Some(stored.Event, recorded.Meta.Key.Value)
            | _ -> None
        | Error reason -> failtest reason)

let private record (h: Harness) (id: DecisionId) =
    match h.Run(LedgerService.get h.Service id) with
    | Ok { Decision = Some record } -> record
    | other -> failtest (string other)

/// A settled repository decision anchored to lines 4-6 of src/retry.fs, with HEAD at c1 (that file as
/// `before`) recorded as the baseline.
let private setup () =
    let h = harness ()
    let git = FakeGit()
    git.Commit("c1", [], [ path, before ])

    let id =
        (h.Open(repoRequest "retry-span" "Keep the retry loop bounded?" None [ anchor ])).Id

    h.Settle(id, Answer.Choose(Key "a")) |> ignore
    Expect.isEmpty (followHead h git) "the first sync follows nothing"
    h, git, id

let private moved (lines: int) =
    Anchors.moveTo { Start = 4 + lines; End = 6 + lines } anchor

/// How many trace events with a message were recorded.
let private traced (h: Harness) (message: string) : int =
    h.Fakes.Traces.Records
    |> List.filter (fun record ->
        match record with
        | EventRecorded(_, _, m, _, _) -> m = message
        | _ -> false)
    |> List.length

let private golden =
    Path.Combine(root, "tests", "Lem.Ledger.Host.Tests", "golden", "git-anchors-v1.jsonl")

[<Tests>]
let tests =
    testList
        "Ledger git anchors"
        [
            test "without a baseline HEAD is recorded and nothing is written" {
                let h, _, id = setup ()
                Expect.equal (WorkingStore.anchoredAt h.Store workspace) (Some "c1") "the baseline"
                Expect.isEmpty (anchorEvents h id) "nothing written"
            }

            test "while no decision has a code span the baseline is recorded and moves, and nothing is followed" {
                let h = harness ()
                let git = FakeGit()
                git.Commit("c1", [], [ path, before ])
                Expect.isEmpty (followHead h git) "nothing"
                Expect.equal (WorkingStore.anchoredAt h.Store workspace) (Some "c1") "the first baseline"
                git.Commit("c2", [ "c1" ], [ path, [ "// a" ] @ before ])
                Expect.isEmpty (followHead h git) "nothing"
                Expect.equal (WorkingStore.anchoredAt h.Store workspace) (Some "c2") "the baseline moved"
            }

            test "the first commit after the first anchored decision is followed: an edit inside the span loses it" {
                let h = harness ()
                let git = FakeGit()
                git.Commit("c1", [], [ path, before ])
                // The sync at a turn's start, before the turn anchors the workspace's first decision.
                Expect.isEmpty (followHead h git) "nothing anchored yet"

                let id =
                    (h.Open(repoRequest "retry-span" "Keep the retry loop bounded?" None [ anchor ])).Id

                h.Settle(id, Answer.Choose(Key "a")) |> ignore
                // A commit made outside lem edits the span; the next client read syncs.
                git.Commit("c2", [ "c1" ], [ path, before |> List.mapi (fun i l -> if i = 4 then "changed" else l) ])
                followHead h git |> ignore
                Expect.equal (anchorEvents h id |> List.map fst) [ DecisionEvent.AnchorLost anchor ] "lost"
                Expect.isTrue (record h id).Stale "stale"
            }

            test "a decision an import followed is not followed again from the baseline" {
                let h = harness ()
                let git = FakeGit()
                // Repetitive code: lines 3-4 read the same at c1 and at c2, which inserts two lines above.
                let cycle =
                    [
                        for _ in 1..4 do
                            yield! [ "let a = 1"; "let b = 2" ]
                    ]

                let shifted = [ "// n1"; "// n2" ] @ cycle
                git.Commit("c1", [], [ path, cycle ])
                Expect.isEmpty (followHead h git) "c1 is the baseline"
                git.Commit("c2", [ "c1" ], [ path, shifted ])
                // Another clone anchored lines 3-4 of c2 and committed the decision in c2.
                let at =
                    Anchor.CodeSpan(path, { Start = 3; End = 4 }, Anchors.spanDigest (text shifted.[2..3]))

                let id = (h.Open(repoRequest "cycle-span" "Keep the pair?" None [ at ])).Id

                h.Settle(id, Answer.Choose(Key "a")) |> ignore

                let newest =
                    h.Log.Events(LedgerMachine.stream storeId id)
                    |> List.last
                    |> fun recorded ->
                        match EventSchema.decode LedgerMachine.schema recorded.Event with
                        | Ok stored -> stored.Hash
                        | Error reason -> failtest reason

                git.Added(newest, "c2")

                h.Run(
                    GitAnchors.afterImport
                        h.Service
                        repo
                        (anchoring git GitFollow.Follow)
                        (Map.ofList [ id, [ newest ] ])
                )

                Expect.isEmpty (anchorEvents h id) "not moved by c1..c2"
                Expect.equal (record h id).Anchors [ at ] "where c2 has it"
                Expect.equal (WorkingStore.anchoredAt h.Store workspace) (Some "c2") "the baseline moved"
            }
            test "a descendant commit that inserts lines above a settled span moves it once" {
                let h, git, id = setup ()
                git.Commit("c2", [ "c1" ], [ path, [ "// a"; "// b"; "// c" ] @ before ])
                let followed = followHead h git
                Expect.equal (followed |> List.map (fun f -> f.Moved, f.Lost)) [ [ moved 3 ], [] ] "moved"

                Expect.equal
                    (anchorEvents h id)
                    [
                        DecisionEvent.Reanchored [ moved 3 ], "git/c1..c2/reanchor/" + id.Value + "/" + path
                    ]
                    "one Reanchored, keyed by the transition"

                Expect.isFalse (record h id).Stale "a move is not stale"
                Expect.equal (WorkingStore.anchoredAt h.Store workspace) (Some "c2") "the baseline moved"
                Expect.isEmpty (followHead h git) "the same HEAD follows nothing"

                Expect.equal (traced h "ledger.anchors.git") 1 "traced once"
            }

            test "an edit inside the span loses it, and the decision is stale" {
                let h, git, id = setup ()
                git.Commit("c2", [ "c1" ], [ path, before |> List.mapi (fun i l -> if i = 4 then "changed" else l) ])
                followHead h git |> ignore
                Expect.equal (anchorEvents h id |> List.map fst) [ DecisionEvent.AnchorLost anchor ] "lost"
                Expect.isTrue (record h id).Stale "stale"
            }

            test "a deleted file loses the span" {
                let h, git, id = setup ()
                git.Commit("c2", [ "c1" ], [ "src/other.fs", [ "x" ] ])
                followHead h git |> ignore
                Expect.equal (anchorEvents h id |> List.map fst) [ DecisionEvent.AnchorLost anchor ] "lost"
                Expect.isTrue (record h id).Stale "stale"
            }

            test "a move to a commit that does not descend from the baseline only moves spans (G1)" {
                let h, git, id = setup ()

                let other =
                    Anchor.CodeSpan("src/other.fs", { Start = 1; End = 1 }, Anchors.spanDigest "x\n")

                let second = (h.Open(repoRequest "other-span" "Keep x?" None [ other ])).Id

                h.Settle(second, Answer.Choose(Key "a")) |> ignore
                git.Commit("c1b", [ "c1" ], [ path, before; "src/other.fs", [ "x" ] ])
                followHead h git |> ignore
                Expect.isEmpty (anchorEvents h second) "added at c1b: nothing to follow"

                // Another branch from c1: lines inserted above the span, and src/other.fs never existed.
                git.Commit("c2", [ "c1" ], [ path, [ "// a"; "// b" ] @ before ])
                followHead h git |> ignore
                Expect.equal (anchorEvents h id |> List.map fst) [ DecisionEvent.Reanchored [ moved 2 ] ] "moved"
                Expect.isEmpty (anchorEvents h second) "never lost on a switch"
                Expect.isFalse (record h second).Stale "not stale"
                Expect.equal (WorkingStore.anchoredAt h.Store workspace) (Some "c2") "the baseline moved"

                // Back: the span moves back, under a key of its own.
                git.Checkout "c1b"
                followHead h git |> ignore

                Expect.equal
                    (anchorEvents h id |> List.map fst)
                    [ DecisionEvent.Reanchored [ moved 2 ]; DecisionEvent.Reanchored [ anchor ] ]
                    "moved back"

                // And to c2 again: the same transition a second time is followed again (`/1`).
                git.Checkout "c2"
                followHead h git |> ignore

                Expect.equal
                    (anchorEvents h id |> List.map snd |> List.last)
                    ("git/c1b..c2/1/reanchor/" + id.Value + "/" + path)
                    "a key of its own"

                Expect.equal (record h id).Anchors [ moved 2 ] "where c2 has it"
            }

            test "a crash between the commands and the baseline's record sends nothing twice" {
                let h, git, id = setup ()
                git.Commit("c2", [ "c1" ], [ path, [ "// a" ] @ before ])
                followHead h git |> ignore

                // The host crashed before the transition's record: the log keeps only the first baseline.
                let stream = GitAnchored.stream storeId

                let crashed =
                    copyWhere (fun s (recorded: Recorded<Payload>) -> s <> stream || recorded.Seq = 1L) h.Log

                let h2 = startOn h.Fakes crashed
                Expect.equal (WorkingStore.anchoredAt h2.Store workspace) (Some "c1") "the old baseline"
                Expect.isEmpty (followHead h2 git |> List.filter (fun f -> f.Refused.IsSome)) "nothing refused"
                Expect.equal (anchorEvents h2 id |> List.map fst) [ DecisionEvent.Reanchored [ moved 1 ] ] "once"
                Expect.equal (WorkingStore.anchoredAt h2.Store workspace) (Some "c2") "recorded now"

                let h3 = restart h2
                Expect.equal (WorkingStore.anchoredAt h3.Store workspace) (Some "c2") "after a restart"
            }

            test "a turn that followed an edit already leaves nothing for its commit" {
                let h, git, id = setup ()
                let after = [ "// a"; "// b" ] @ before

                let turn =
                    [
                        {
                            Path = path
                            Before = Some(text before)
                            After = Some(text after)
                        }
                    ]

                h.Run(Anchoring.follow h.Service (GitAnchors.visible h.Store repo) "session/s1#7" turn)
                |> ignore

                git.Commit("c2", [ "c1" ], [ path, after ])
                Expect.isEmpty (followHead h git) "nothing more"
                Expect.equal (anchorEvents h id |> List.length) 1 "the turn's Reanchored only"
            }

            test "session and discarded decisions are left alone" {
                let h, git, id = setup ()

                let session =
                    (h.Open
                        { request with
                            Key = Key "session-span"
                            Anchors = [ anchor ]
                        })
                        .Id

                let discarded = (h.Open(repoRequest "discarded-span" "Bounded?" None [ anchor ])).Id

                ok (h.Run(LedgerService.discard h.Service alice discarded)) |> ignore
                git.Commit("c2", [ "c1" ], [ path, [ "// a" ] @ before ])
                followHead h git |> ignore
                Expect.equal (anchorEvents h id).Length 1 "the repository's decision moved"
                Expect.isEmpty (anchorEvents h session) "the session's untouched"
                Expect.isEmpty (anchorEvents h discarded) "the discarded one untouched"
            }

            test "with ledger.anchors.git off nothing is written or recorded" {
                let h = harness ()
                let git = FakeGit()
                git.Commit("c1", [], [ path, before ])

                let id =
                    (h.Open(repoRequest "retry-span" "Keep the retry loop bounded?" None [ anchor ])).Id

                h.Run(GitAnchors.afterImport h.Service repo (anchoring git GitFollow.Off) Map.empty)
                git.Commit("c2", [ "c1" ], [ path, [ "// a" ] @ before ])
                h.Run(GitAnchors.afterImport h.Service repo (anchoring git GitFollow.Off) Map.empty)
                Expect.isNone (WorkingStore.anchoredAt h.Store workspace) "no baseline"
                Expect.isEmpty (anchorEvents h id) "nothing written"

                // Following: the first sync records c2, the next commit moves the span.
                h.Run(GitAnchors.afterImport h.Service repo (anchoring git GitFollow.Follow) Map.empty)
                git.Commit("c3", [ "c2" ], [ path, [ "// a"; "// b" ] @ before ])
                h.Run(GitAnchors.afterImport h.Service repo (anchoring git GitFollow.Follow) Map.empty)
                Expect.equal (anchorEvents h id |> List.map fst) [ DecisionEvent.Reanchored [ moved 2 ] ] "followed"
            }

            test "a defect is traced, and the baseline does not move" {
                let h, git, id = setup ()
                git.Commit("c2", [ "c1" ], [ path, [ "// a" ] @ before ])

                let broken =
                    { anchoring git GitFollow.Follow with
                        Tree =
                            { git.Tree with
                                Read = fun _ _ -> Task.FromException<string option>(IOException "disk")
                            }
                    }

                h.Run(GitAnchors.afterImport h.Service repo broken Map.empty)

                Expect.equal (traced h "ledger.anchors.failed") 1 "traced"
                Expect.equal (WorkingStore.anchoredAt h.Store workspace) (Some "c1") "not moved"
                Expect.isEmpty (anchorEvents h id) "nothing written"
            }

            test "an imported decision whose commit predates a code change is followed from the commit that added it" {
                let h = harness ()
                let git = FakeGit()
                git.Commit("c1", [], [ path, before ])
                // This clone has no baseline and no anchored decision yet; the import brings one settled at c1.
                let id =
                    (h.Open(repoRequest "retry-span" "Keep the retry loop bounded?" None [ anchor ])).Id

                h.Settle(id, Answer.Choose(Key "a")) |> ignore

                let newest =
                    h.Log.Events(LedgerMachine.stream storeId id)
                    |> List.last
                    |> fun recorded ->
                        match EventSchema.decode LedgerMachine.schema recorded.Event with
                        | Ok stored -> stored.Hash
                        | Error reason -> failtest reason

                git.Added(newest, "c1")
                git.Commit("c2", [ "c1" ], [ path, [ "// a"; "// b"; "// c"; "// d" ] @ before ])

                h.Run(
                    GitAnchors.afterImport
                        h.Service
                        repo
                        (anchoring git GitFollow.Follow)
                        (Map.ofList [ id, [ newest ] ])
                )

                Expect.equal
                    (anchorEvents h id)
                    [
                        DecisionEvent.Reanchored [ moved 4 ],
                        "git/import/" + newest.Value + "/reanchor/" + id.Value + "/" + path
                    ]
                    "lined up with this clone's code"

                Expect.equal (WorkingStore.anchoredAt h.Store workspace) (Some "c2") "HEAD is the first baseline"
            }

            test "the git-anchors stream's version 1, as kept" {
                let h = harness ()
                h.Run(WorkingStore.recordAnchoredAt h.Store workspace None "c1")
                h.Run(WorkingStore.recordAnchoredAt h.Store workspace (Some "c1") "c2")
                h.Run(WorkingStore.recordAnchoredAt h.Store workspace (Some "c2") "c1")
                h.Run(WorkingStore.recordAnchoredAt h.Store workspace (Some "c1") "c2")

                let recorded = h.Log.Events(GitAnchored.stream storeId)

                let written =
                    recorded
                    |> List.map (fun r -> Json.serializeCanonical r.Event.Data + "\n")
                    |> String.concat ""

                Expect.equal
                    (recorded |> List.map _.Meta.Key.Value)
                    [
                        "git/" + workspace + "/c1"
                        "git/" + workspace + "/c1..c2"
                        "git/" + workspace + "/c2..c1"
                        "git/" + workspace + "/c1..c2/1"
                    ]
                    "keyed by the transitions"

                if Environment.GetEnvironmentVariable "UPDATE_GOLDEN" = "1" then
                    File.WriteAllText(golden, written)

                Expect.equal written (File.ReadAllText golden) "the entries version 1 wrote"

                for line in File.ReadAllText(golden).Split('\n', StringSplitOptions.RemoveEmptyEntries) do
                    match Json.parse line with
                    | Error e -> failtest (string e)
                    | Ok json ->
                        match EventSchema.decode GitAnchored.schema { Version = 1; Data = json } with
                        | Ok entry ->
                            Expect.equal
                                (Json.serializeCanonical (GitAnchored.entry.Encode entry))
                                line
                                "read and written back the same"
                        | Error reason -> failtest reason

                let restarted = restart h
                Expect.equal (WorkingStore.anchoredAt restarted.Store workspace) (Some "c2") "read back at a start"
                Expect.equal (restarted.Store.Transitions(workspace, "c1", "c2")) 2 "and the transitions"
            }

            test "a first baseline taken again gets a key of its own, and a restart reads the same baseline" {
                let h = harness ()
                h.Run(WorkingStore.recordAnchoredAt h.Store workspace None "c1")
                h.Run(WorkingStore.recordAnchoredAt h.Store workspace (Some "c1") "c2")
                // A rewritten history: the baseline c2 is unknown, and c1 is HEAD again.
                h.Run(WorkingStore.recordAnchoredAt h.Store workspace None "c1")

                Expect.equal
                    (h.Log.Events(GitAnchored.stream storeId) |> List.map _.Meta.Key.Value)
                    [
                        "git/" + workspace + "/c1"
                        "git/" + workspace + "/c1..c2"
                        "git/" + workspace + "/c1/1"
                    ]
                    "appended under a key of its own"

                Expect.equal (WorkingStore.anchoredAt h.Store workspace) (Some "c1") "in memory"
                Expect.equal (WorkingStore.anchoredAt (restart h).Store workspace) (Some "c1") "after a restart"
            }
        ]
