/// The ledger's export to the workspace's git store (T302e, real git): settled repository decisions of an
/// opted-in workspace appear as untracked files, byte for byte; nothing is staged or committed; restarts
/// export nothing again; session, open and path-scoped decisions never appear.
module Lem.Host.Tests.LedgerGitTests

open System
open System.IO
open System.Threading
open Expecto
open Lem.Effects
open Lem.Machines.Host
open Lem.Sdk
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Host
open Lem.Host.Tests.Support

/// Runs git in a place's workspace.
let private gitIn (p: Place) (args: string list) : string =
    let start = Diagnostics.ProcessStartInfo("git", args)
    start.WorkingDirectory <- p.Workspace
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true

    for name, value in
        [
            "GIT_AUTHOR_NAME", "test"
            "GIT_AUTHOR_EMAIL", "test@localhost"
            "GIT_COMMITTER_NAME", "test"
            "GIT_COMMITTER_EMAIL", "test@localhost"
        ] do
        start.Environment[name] <- value

    use proc = Diagnostics.Process.Start start |> nonNull
    let out = proc.StandardOutput.ReadToEnd()
    let err = proc.StandardError.ReadToEnd()
    proc.WaitForExit()

    if proc.ExitCode <> 0 then
        failtest $"""git {String.concat " " args}: {err}"""

    out

/// A place whose workspace is a git repository with one commit.
let private repository (name: string) : Place =
    let p = place name
    gitIn p [ "init"; "-q" ] |> ignore
    p.Write("base.txt", "base\n")
    gitIn p [ "add"; "-A" ] |> ignore
    gitIn p [ "commit"; "-q"; "-m"; "base" ] |> ignore
    p

/// `lem ledger init`: the repository's id and the git store's README.
let private init (opts: HostOptions) : string =
    match waitFor 60.0 (LedgerClient.run opts LedgerCommand.Init) with
    | Ok _ ->
        let file = HostPaths.projectRepo opts.Workspace

        match LedgerRepoFile.parse file (File.ReadAllText file) with
        | Ok id -> id
        | Error e -> failtest e
    | Error e -> failtest (String.concat "\n" e)

let private alice: Person =
    {
        User = UserId "user:alice"
        Via = "tests"
        Key = None
    }

let private run (host: Host) (effect: Eff<HostEnv, 'T>) : 'T = waitFor 60.0 (Eff.run host.Env effect)

let private ok (result: Result<'T, LedgerError>) : 'T =
    match result with
    | Ok value -> value
    | Error e -> failtest (string e)

/// An agent opens a decision of the repository on a running host.
let private openRepo (host: Host) (repo: string) (key: string) : DecisionId =
    let caller: LedgerCaller =
        {
            Actor = Actor.Agent "build"
            By = Lem.Machines.Attribution.create "system" "kernel"
            Key = Some("tests/" + key)
        }

    let request =
        { Decisions.request key with
            Scope = Scope.Repo { Repo = repo; Path = None }
        }

    (ok (run host (LedgerService.openDecision host.Ledger caller request))).Id

let private settle (host: Host) (decision: DecisionId) (key: string) =
    ok (run host (LedgerService.settle host.Ledger alice decision (Answer.Choose(Key key)) None 0))
    |> ignore

let private chainOf (host: Host) (decision: DecisionId) : StoredEvent list =
    run host (EventLog.readAll host.Ledger.Store.Log (LedgerMachine.stream host.Ledger.Store.Id decision) 0L)
    |> List.map _.Event

let private exporter (host: Host) : GitExporter =
    match host.GitExporter with
    | Some exporter -> exporter
    | None -> failtest "the host exports nothing"

let private until (what: string) (condition: unit -> bool) =
    let deadline = DateTime.UtcNow.AddSeconds 60.0

    while not (condition ()) do
        if DateTime.UtcNow > deadline then
            failtest $"never: {what}"

        Thread.Sleep 20

/// Waits until the exporter has handled every event of a decision.
let private handled (host: Host) (decision: DecisionId) =
    let length = int64 (chainOf host decision).Length
    until $"{decision} handled" (fun () -> LedgerCursor.position decision (exporter host).Seen >= length)

/// The event files of the git store, relative to the workspace (`/`-separated), sorted.
let private files (p: Place) : string list =
    let dir = LedgerStoreProviders.directory p.Workspace

    if Directory.Exists dir then
        Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories)
        |> Array.map (fun path -> Path.GetRelativePath(p.Workspace, path).Replace('\\', '/'))
        |> Array.sort
        |> List.ofArray
    else
        []

/// The files a chain's events are in.
let private pathsOf (chain: StoredEvent list) : string list =
    chain |> List.map (fun e -> GitLayout.path e.Decision e.Hash) |> List.sort

let private lines (text: string) : string list =
    text.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

[<Tests>]
let tests =
    testList
        "Ledger git export"
        [
            test "uncommitted files: renames and copies on either side skip their source path" {
                let decision (key: string) =
                    Hash.decisionId (Scope.Session "s1") (Key key)

                let hash = EventHash("sha256:" + String.replicate 64 "a")
                let file (key: string) = GitLayout.path (decision key) hash

                let status =
                    String.concat
                        "\000"
                        [
                            "?? " + file "untracked"
                            // Renamed in the worktree (Y = R, e.g. after intent-to-add): the source follows.
                            " R " + file "renamed"
                            file "worktree-source"
                            // Renamed in the index, the workspace below the repository's top level.
                            "R  sub/" + file "staged"
                            "sub/" + file "index-source"
                            " C " + file "copied"
                            file "copy-source"
                            " M README.md"
                            ""
                        ]

                Expect.equal
                    (LedgerGitFiles.decisionsOf status)
                    (Set.ofList
                        [
                            decision "untracked"
                            decision "renamed"
                            decision "staged"
                            decision "copied"
                        ])
                    "each entry's own path only"
            }

            testCase
                "a settlement appears as untracked files with the same hashes and parents; nothing is staged or committed"
            <| fun () ->
                let p = repository "ledger-git-settle"
                let opts = options p (Model()) []
                let repo = init opts
                Expect.isTrue (File.Exists(LedgerGitFiles.readmePath p.Workspace)) "init writes the README"
                let host = start opts

                try
                    let decision = openRepo host repo "retry"
                    settle host decision "a"
                    let chain = chainOf host decision
                    until "the files" (fun () -> files p = pathsOf chain)

                    for event in chain do
                        let text =
                            File.ReadAllText(Path.Combine(p.Workspace, GitLayout.path event.Decision event.Hash))

                        Expect.equal (GitLayout.parse text) (Ok event) "the same event: hash, parents and members"

                    Expect.equal ((gitIn p [ "rev-list"; "--count"; "HEAD" ]).Trim()) "1" "nothing committed"
                    Expect.equal (gitIn p [ "diff"; "--cached"; "--name-only" ]) "" "nothing staged"

                    let status = lines (gitIn p [ "status"; "--porcelain"; "--untracked-files=all" ])

                    Expect.all status (fun line -> line.StartsWith("?? ", StringComparison.Ordinal)) "untracked"

                    Expect.containsAll
                        status
                        (pathsOf chain |> List.map (fun path -> "?? " + path))
                        "every event's file"

                    // `lem ledger list`/`show` mark it until the files are committed.
                    Expect.equal
                        (run host (LedgerGitFiles.uncommitted p.Workspace))
                        (Set.singleton decision)
                        "uncommitted"

                    let listed = LedgerService.query host.Ledger LedgerQuery.all

                    match LedgerCommand.render true false (Set.singleton decision) listed with
                    | [ line ] -> Expect.stringEnds line " [uncommitted]" "marked in the list"
                    | other -> failtest $"{other}"

                    let record = (ok (run host (LedgerService.get host.Ledger decision))).Decision.Value

                    Expect.contains
                        (LedgerCommand.show true record)
                        "  uncommitted: its files in .lem/ledger are not committed"
                        "marked in show"

                    gitIn p [ "add"; "-A" ] |> ignore
                    gitIn p [ "commit"; "-q"; "-m"; "decisions" ] |> ignore
                    Expect.isEmpty (run host (LedgerGitFiles.uncommitted p.Workspace)) "committed"
                finally
                    stop host

            testCase "a person's why exports the next prefix"
            <| fun () ->
                let p = repository "ledger-git-why"
                let opts = options p (Model()) []
                let repo = init opts
                let host = start opts

                try
                    let decision = openRepo host repo "retry"
                    settle host decision "b"
                    let settled = chainOf host decision
                    until "the settlement's files" (fun () -> files p = pathsOf settled)

                    ok (run host (LedgerService.setWhy host.Ledger alice decision "Failing fast surfaces outages."))
                    |> ignore

                    let chain = chainOf host decision
                    until "the why's file" (fun () -> files p = pathsOf chain)

                    match chain |> List.skip settled.Length with
                    | [ why ] ->
                        match why.Event with
                        | DecisionEvent.WhySet _ -> ()
                        | other -> failtest $"{other}"
                    | other -> failtest $"{other}"
                finally
                    stop host

            testCase "a restart exports nothing again, and never brings back a file that went away"
            <| fun () ->
                let p = repository "ledger-git-restart"
                let opts = options p (Model()) []
                let repo = init opts
                let host = start opts

                let decision, chain =
                    try
                        let decision = openRepo host repo "retry"
                        settle host decision "a"
                        let chain = chainOf host decision
                        until "the files" (fun () -> files p = pathsOf chain)
                        decision, chain
                    finally
                        stop host

                let texts () =
                    files p
                    |> List.map (fun path -> path, File.ReadAllText(Path.Combine(p.Workspace, path)))

                let before = texts ()
                let host = start opts
                // Read before the exporter could record anything.
                let inGit = host.Ledger.Store.InGit

                try
                    Expect.equal
                        (inGit |> Map.tryFind decision)
                        (Some(chain |> List.map _.Hash |> Set.ofList))
                        "the index says what is in git"

                    handled host decision
                    Expect.equal (texts ()) before "the same files"
                    Expect.equal host.Ledger.Store.InGit inGit "nothing recorded again"
                finally
                    stop host

                // A file deleted (a reset, a person): it is not exported again.
                let gone = Path.Combine(p.Workspace, GitLayout.path decision (List.last chain).Hash)
                File.Delete gone
                let host = start opts

                try
                    handled host decision
                    Expect.isFalse (File.Exists gone) "not restored"
                finally
                    stop host

            testCase "nothing is exported without opting in, nor session, open or path-scoped decisions"
            <| fun () ->
                // Not opted in: the repository's id, but no .lem/ledger.
                let p = repository "ledger-git-off"
                let opts = options p (Model()) []
                let repo = init opts
                Directory.Delete(LedgerStoreProviders.directory p.Workspace, true)
                let host = start opts

                try
                    Expect.isNone host.GitExporter "no exporter"
                    let decision = openRepo host repo "retry"
                    settle host decision "a"
                    Expect.isFalse (Directory.Exists(LedgerStoreProviders.directory p.Workspace)) "no files"
                finally
                    stop host

                // Opted in, no repository id (no .lem/repo.json): nothing either.
                let q = repository "ledger-git-noid"
                Directory.CreateDirectory(LedgerStoreProviders.directory q.Workspace) |> ignore
                let host = start (options q (Model()) [])

                try
                    Expect.isNone host.GitExporter "no portable id"
                finally
                    stop host

                // Opted in: a session decision, an open one, and one under the workspace's path (an alias).
                let r = repository "ledger-git-kinds"
                let opts = options r (Model()) []
                let repo = init opts
                let host = start opts

                try
                    let session = (Decisions.openOn host "session").Id
                    settle host session "a"
                    let pending = openRepo host repo "pending"

                    // Promoted to the workspace's path (before T302a): an alias, never exported.
                    let aliased = (Decisions.openOn host "aliased").Id
                    settle host aliased "b"
                    let head = (chainOf host aliased |> List.last).Hash

                    let pathScope =
                        Scope.Repo
                            {
                                Repo = HostRepo.id r.Workspace
                                Path = None
                            }

                    // Then to the portable id: the chain names the path, so it is refused.
                    let promoted =
                        Hash.chain
                            (Some head)
                            aliased
                            "user:alice"
                            1L
                            [
                                DecisionEvent.Promoted pathScope
                                DecisionEvent.Promoted(Scope.Repo { Repo = repo; Path = None })
                            ]

                    let store = LedgerService.ledgerStore host.Ledger

                    match waitFor 60.0 (store.Append [ promoted.Head ] CancellationToken.None) with
                    | Ok _ -> ()
                    | Error e -> failtest $"{e}"

                    let settledLater = openRepo host repo "later"
                    settle host settledLater "a"
                    handled host settledLater
                    handled host pending
                    Expect.equal (files r) (pathsOf (chainOf host settledLater)) "only the settled repository decision"

                    match waitFor 60.0 (store.Append promoted CancellationToken.None) with
                    | Ok _ -> ()
                    | Error e -> failtest $"{e}"

                    handled host aliased
                    Expect.equal (files r) (pathsOf (chainOf host settledLater)) "a chain that names a path is refused"
                    Expect.isFalse (host.Ledger.Store.InGit.ContainsKey aliased) "never in git"
                finally
                    stop host
        ]
