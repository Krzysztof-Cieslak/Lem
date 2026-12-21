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

/// Runs git in a directory.
let private gitAt (directory: string) (args: string list) : string =
    let start = Diagnostics.ProcessStartInfo("git", args)
    start.WorkingDirectory <- directory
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

/// Runs git in a place's workspace.
let internal gitIn (p: Place) (args: string list) : string = gitAt p.Workspace args

/// A place whose workspace is a git repository with one commit.
let internal repository (name: string) : Place =
    let p = place name
    gitIn p [ "init"; "-q" ] |> ignore
    p.Write("base.txt", "base\n")
    gitIn p [ "add"; "-A" ] |> ignore
    gitIn p [ "commit"; "-q"; "-m"; "base" ] |> ignore
    p

/// `lem ledger init`: the repository's id and the git store's README.
let internal init (opts: HostOptions) : string =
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
let internal openRepo (host: Host) (repo: string) (key: string) : DecisionId =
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

let internal settle (host: Host) (decision: DecisionId) (key: string) =
    ok (run host (LedgerService.settle host.Ledger alice decision (Answer.Choose(Key key)) None 0))
    |> ignore

let internal chainOf (host: Host) (decision: DecisionId) : StoredEvent list =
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
let internal files (p: Place) : string list =
    let dir = LedgerStoreProviders.directory p.Workspace

    if Directory.Exists dir then
        Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories)
        |> Array.map (fun path -> Path.GetRelativePath(p.Workspace, path).Replace('\\', '/'))
        |> Array.sort
        |> List.ofArray
    else
        []

/// The files a chain's events are in.
let internal pathsOf (chain: StoredEvent list) : string list =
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

            testCase "init ignores the store's temporary files: git add -A never stages them"
            <| fun () ->
                let p = repository "ledger-git-ignore"
                init (options p (Model()) []) |> ignore
                Expect.equal (File.ReadAllText(LedgerGitFiles.ignorePath p.Workspace)) GitLayout.ignoreText "written"
                // What an export leaves while it writes: an event's temporary file, and the host's own on the way.
                let decision =
                    Path.Combine(LedgerStoreProviders.directory p.Workspace, "d-1f4ba441bd1513d3")

                Directory.CreateDirectory decision |> ignore
                File.WriteAllText(Path.Combine(decision, "." + String.replicate 64 "a" + ".json.tmp"), "{}")
                File.WriteAllText(Path.Combine(decision, ".." + String.replicate 64 "b" + ".json.0123abcd.tmp"), "{}")
                gitIn p [ "add"; "-A" ] |> ignore

                Expect.equal
                    (lines (gitIn p [ "diff"; "--cached"; "--name-only" ]) |> List.sort)
                    [ ".lem/ledger/.gitignore"; ".lem/ledger/README.md"; ".lem/repo.json" ]
                    "the store's files, no temporary file"

            testCase "a workspace opted in before the .gitignore gets it at its next export"
            <| fun () ->
                let p = repository "ledger-git-ignore-later"
                let opts = options p (Model()) []
                let repo = init opts
                let ignore = LedgerGitFiles.ignorePath p.Workspace
                File.Delete ignore
                let host = start opts

                try
                    let decision = openRepo host repo "retry"
                    Expect.isFalse (File.Exists ignore) "not before an export"
                    settle host decision "a"
                    handled host decision
                    Expect.equal (File.ReadAllText ignore) GitLayout.ignoreText "written by the export"
                    Expect.equal (files p) (pathsOf (chainOf host decision)) "and the event files"
                finally
                    stop host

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
                        (LedgerCommand.show true Map.empty None record)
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
                Scratch.deleteTree (LedgerStoreProviders.directory p.Workspace)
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

/// Two clones of a bare repository, each with its own host's data (T302f): `a` made the first commit, ran
/// `lem ledger init` and pushed; `b` cloned it. The repository's portable id.
let private clones (name: string) : Place * Place * string =
    let bare = Scratch.directory (name + "-bare")
    gitAt bare [ "init"; "-q"; "--bare"; "--initial-branch=main" ] |> ignore
    let a = place (name + "-a")
    gitIn a [ "clone"; "-q"; bare; "." ] |> ignore
    gitIn a [ "checkout"; "-q"; "-b"; "main" ] |> ignore
    a.Write("base.txt", "base\n")
    let repo = init (options a (Model()) [])
    gitIn a [ "add"; "-A" ] |> ignore
    gitIn a [ "commit"; "-q"; "-m"; "base" ] |> ignore
    gitIn a [ "push"; "-q"; "origin"; "main" ] |> ignore
    let b = place (name + "-b")
    gitIn b [ "clone"; "-q"; bare; "." ] |> ignore
    a, b, repo

/// Commits everything in a clone and pushes it.
let private push (p: Place) (message: string) =
    gitIn p [ "add"; "-A" ] |> ignore
    gitIn p [ "commit"; "-q"; "-m"; message ] |> ignore
    gitIn p [ "push"; "-q"; "origin"; "main" ] |> ignore

/// Pulls into a clone, merging when the histories diverged.
let private pull (p: Place) =
    gitIn p [ "pull"; "-q"; "--no-rebase"; "--no-edit"; "origin"; "main" ] |> ignore

let private importer (host: Host) : GitImporter =
    match host.GitImporter with
    | Some importer -> importer
    | None -> failtest "the host imports nothing"

/// Imports the git store now (what a turn's start and a client's read do).
let private sync (host: Host) : GitImport =
    waitFor 60.0 ((importer host).Sync CancellationToken.None)

let private recordOf (host: Host) (decision: DecisionId) : DecisionRecord =
    match (ok (run host (LedgerService.get host.Ledger decision))).Decision with
    | Some record -> record
    | None -> failtest $"no {decision}"

/// `lem ledger <command>` on a host's ledger, as the OS user.
let private ledgerCommand (p: Place) (host: Host) (command: LedgerCommand) : string list =
    let ops =
        LedgerOps.local host.Ledger alice (LedgerGitFiles.uncommitted p.Workspace) (LedgerGitFiles.addedIn p.Workspace)

    match run host (LedgerCommand.run ops command) with
    | Ok lines -> lines
    | Error e -> failtest (String.concat "\n" e)

let private reopen (host: Host) (decision: DecisionId) (reason: string) =
    ok (run host (LedgerService.reopen host.Ledger alice decision (Some reason)))
    |> ignore

let private hashesOf (chain: StoredEvent list) : Set<EventHash> = chain |> List.map _.Hash |> Set.ofList

/// A decision both clones have, settled `a` on `a`, committed, pushed and pulled into `b`.
let private shared (a: Place, ha: Host) (b: Place, hb: Host) (repo: string) : DecisionId =
    let decision = openRepo ha repo "retry"
    settle ha decision "a"
    until "a's files" (fun () -> files a = pathsOf (chainOf ha decision))
    push a "settle retry"
    pull b
    sync hb |> ignore
    decision

[<Tests>]
let importTests =
    testList
        "Ledger git import"
        [
            testCase "a settlement committed in one clone is the other's after a pull, with the same hashes"
            <| fun () ->
                let a, b, repo = clones "ledger-import-pull"
                let ha = start (options a (Model()) [])
                let hb = start (options b (Model()) [])

                try
                    let decision = openRepo ha repo "retry"
                    settle ha decision "a"
                    let chain = chainOf ha decision
                    until "a's files" (fun () -> files a = pathsOf chain)
                    push a "settle retry"

                    Expect.isFalse (sync hb).Read "nothing changed in b yet"
                    Expect.isFalse (hb.Ledger.Store.Projection.Decisions.ContainsKey decision) "not in b yet"

                    pull b
                    // What a client's `ledger/list` runs first.
                    run hb hb.SyncLedger

                    Expect.equal (chainOf hb decision) chain "the same events: hashes, parents and order"
                    Expect.equal (recordOf hb decision).Status DecisionStatus.Settled "settled in b"
                    Expect.equal (recordOf hb decision).Settlement (recordOf ha decision).Settlement "the same answer"

                    Expect.equal
                        (hb.Ledger.Store.InGit |> Map.tryFind decision)
                        (Some(hashesOf chain))
                        "recorded as in git: never exported again"

                    handled hb decision
                    Expect.equal (files b) (pathsOf chain) "no new files in b"
                    Expect.equal (gitIn b [ "status"; "--porcelain" ]) "" "nothing to commit in b"
                    Expect.isFalse (sync hb).Read "the fingerprint is unchanged: nothing is read"
                finally
                    stop hb
                    stop ha

            testCase
                "different settlements on two branches conflict after a merge until a person resolves; the resolution travels back"
            <| fun () ->
                let a, b, repo = clones "ledger-import-conflict"
                let ha = start (options a (Model()) [])
                let hb = start (options b (Model()) [])

                try
                    let decision = shared (a, ha) (b, hb) repo

                    // a reopens and settles b; b reopens and keeps a, apart.
                    reopen ha decision "queues are cheaper"
                    settle ha decision "b"
                    until "a's files" (fun () -> files a = pathsOf (chainOf ha decision))
                    push a "settle retry b"

                    reopen hb decision "failing fast is simpler"
                    settle hb decision "a"
                    until "b's files" (fun () -> files b = pathsOf (chainOf hb decision))
                    gitIn b [ "add"; "-A" ] |> ignore
                    gitIn b [ "commit"; "-q"; "-m"; "settle retry a" ] |> ignore

                    pull b
                    let imported = sync hb

                    Expect.equal
                        (imported.Imported |> Map.tryFind decision |> Option.map List.length)
                        (Some 2)
                        "a's reopening and settlement"

                    let record = recordOf hb decision
                    Expect.equal record.Status DecisionStatus.Conflicted "conflicted"
                    Expect.isNone record.Settlement "no settlement in force"

                    Expect.equal
                        (record.Conflict |> List.map (_.Settlement.Answer >> string) |> List.sort)
                        [ string (Answer.Choose(Key "a")); string (Answer.Choose(Key "b")) ]
                        "both candidates"

                    // Agents see the conflict and no answer.
                    let checkedList =
                        LedgerService.check hb.Ledger (CheckQuery.Key(record.Scope, record.Opening.Key))

                    match checkedList.Decisions with
                    | [ summary ] ->
                        Expect.equal summary.Status DecisionStatus.Conflicted "check shows it conflicted"
                        Expect.equal summary.Conflict.Length 2 "with its candidates"
                    | other -> failtest $"{other}"

                    // `lem ledger show` lists the candidates with the commits that added them.
                    let shown = ledgerCommand b hb (LedgerCommand.Show decision.Value)

                    let candidates =
                        shown
                        |> List.filter (fun line -> line.StartsWith("  candidate ", StringComparison.Ordinal))

                    Expect.equal candidates.Length 2 "two candidates"

                    for line in candidates do
                        Expect.stringContains line "by user:alice" "who settled"
                        Expect.stringContains line ", commit " "the commit that added it"

                    // Still conflicted after a restart: only a person resolves it.
                    stop hb
                    let hb' = start (options b (Model()) [])

                    try
                        Expect.equal
                            (recordOf hb' decision).Status
                            DecisionStatus.Conflicted
                            "conflicted after a restart"

                        let chosen =
                            (recordOf hb' decision).Conflict
                            |> List.find (fun c -> c.Settlement.Answer = Answer.Choose(Key "b"))

                        let n =
                            1
                            + ((recordOf hb' decision).Conflict
                               |> List.findIndex (fun c -> c.Event = chosen.Event))

                        Expect.equal
                            (ledgerCommand b hb' (LedgerCommand.Resolve(decision.Value, string n)))
                            [ "resolved " + decision.Value + ": " + string (Answer.Choose(Key "b")) ]
                            "resolved"

                        let resolved = recordOf hb' decision
                        Expect.equal resolved.Status DecisionStatus.Settled "settled"
                        Expect.equal (resolved.Settlement |> Option.map _.Answer) (Some(Answer.Choose(Key "b"))) "b"

                        let chain = chainOf hb' decision
                        until "the resolution's file" (fun () -> files b = pathsOf chain)

                        match (List.last chain) with
                        | {
                              Event = DecisionEvent.ConflictResolved _
                              Parents = parents
                          } -> Expect.equal parents.Length 2 "the resolution merges both branches"
                        | other -> failtest $"{other}"

                        push b "resolve retry"
                        pull a
                        sync ha |> ignore

                        let settled = recordOf ha decision
                        Expect.equal settled.Status DecisionStatus.Settled "a is settled"

                        Expect.equal
                            (settled.Settlement |> Option.map _.Answer)
                            (Some(Answer.Choose(Key "b")))
                            "with the chosen answer"

                        Expect.equal (hashesOf (chainOf ha decision)) (hashesOf chain) "the same events in both"
                    finally
                        stop hb'
                finally
                    stop hb
                    stop ha

            testCase "the same answer on two branches merges without a conflict"
            <| fun () ->
                let a, b, repo = clones "ledger-import-same"
                let ha = start (options a (Model()) [])
                let hb = start (options b (Model()) [])

                try
                    let decision = shared (a, ha) (b, hb) repo

                    reopen ha decision "queues are cheaper"
                    settle ha decision "b"
                    until "a's files" (fun () -> files a = pathsOf (chainOf ha decision))
                    push a "settle retry b"

                    reopen hb decision "queues scale"
                    settle hb decision "b"
                    until "b's files" (fun () -> files b = pathsOf (chainOf hb decision))
                    gitIn b [ "add"; "-A" ] |> ignore
                    gitIn b [ "commit"; "-q"; "-m"; "settle retry b" ] |> ignore
                    let mine = hashesOf (chainOf hb decision)

                    pull b
                    sync hb |> ignore

                    let record = recordOf hb decision
                    Expect.equal record.Status DecisionStatus.Settled "settled"
                    Expect.isEmpty record.Conflict "no candidates"
                    Expect.equal (record.Settlement |> Option.map _.Answer) (Some(Answer.Choose(Key "b"))) "b"

                    Expect.equal
                        (hashesOf (chainOf hb decision))
                        (Set.union mine (hashesOf (chainOf ha decision)))
                        "both branches' events"
                finally
                    stop hb
                    stop ha

            testCase "import is idempotent over restarts"
            <| fun () ->
                let a, b, repo = clones "ledger-import-restart"
                let ha = start (options a (Model()) [])

                let decision, chain =
                    try
                        let decision = openRepo ha repo "retry"
                        settle ha decision "a"
                        let chain = chainOf ha decision
                        until "a's files" (fun () -> files a = pathsOf chain)
                        push a "settle retry"
                        decision, chain
                    finally
                        stop ha

                pull b
                // Imported as the host starts.
                let hb = start (options b (Model()) [])

                let index =
                    try
                        Expect.equal (chainOf hb decision) chain "imported at start"
                        Expect.equal (importer hb).Reads 1 "read once at start"
                        handled hb decision
                        run hb (EventLog.readAll hb.Ledger.Store.Index (LedgerIndex.stream hb.Ledger.Store.Id) 0L)
                    finally
                        stop hb

                let hb = start (options b (Model()) [])

                try
                    let imported = sync hb
                    Expect.isFalse imported.Read "read at start already"
                    Expect.equal (chainOf hb decision) chain "nothing imported again"
                    handled hb decision

                    Expect.equal
                        (run hb (EventLog.readAll hb.Ledger.Store.Index (LedgerIndex.stream hb.Ledger.Store.Id) 0L))
                            .Length
                        index.Length
                        "no new index entries"

                    Expect.equal (files b) (pathsOf chain) "no new files"
                finally
                    stop hb

            testCase "a planted file that names a path-shaped repository is refused"
            <| fun () ->
                let a, b, repo = clones "ledger-import-planted"
                let ha = start (options a (Model()) [])

                let planted =
                    try
                        // A session decision promoted to the workspace's path (before T302a), then to the
                        // portable id: a chain the exporter refuses, written by hand.
                        let aliased = (Decisions.openOn ha "aliased").Id
                        settle ha aliased "b"
                        let head = (chainOf ha aliased |> List.last).Hash

                        let promoted =
                            Hash.chain
                                (Some head)
                                aliased
                                "user:alice"
                                1L
                                [
                                    DecisionEvent.Promoted(
                                        Scope.Repo
                                            {
                                                Repo = HostRepo.id a.Workspace
                                                Path = None
                                            }
                                    )
                                    DecisionEvent.Promoted(Scope.Repo { Repo = repo; Path = None })
                                ]

                        match
                            waitFor 60.0 ((LedgerService.ledgerStore ha.Ledger).Append promoted CancellationToken.None)
                        with
                        | Ok _ -> ()
                        | Error e -> failtest $"{e}"

                        chainOf ha aliased
                    finally
                        stop ha

                for event in planted do
                    b.Write(GitLayout.path event.Decision event.Hash, GitLayout.render event)

                let decision = (List.head planted).Decision
                let hb = start (options b (Model()) [])

                try
                    let imported = sync hb
                    Expect.isFalse imported.Read "refused at start already"
                    Expect.isFalse (hb.Ledger.Store.Projection.Decisions.ContainsKey decision) "never imported"
                    Expect.isFalse (hb.Ledger.Store.InGit.ContainsKey decision) "never in git"

                    // Changed files read again: refused again, with the path.
                    b.Write("more.txt", "more\n")
                    gitIn b [ "add"; "more.txt" ] |> ignore
                    gitIn b [ "commit"; "-q"; "-m"; "more" ] |> ignore
                    let again = sync hb
                    Expect.isTrue again.Read "a new HEAD"

                    match again.Refused |> Map.tryFind decision with
                    | Some reason -> Expect.stringContains reason (HostRepo.id a.Workspace) "the path"
                    | None -> failtest $"{again}"

                    Expect.isFalse (hb.Ledger.Store.Projection.Decisions.ContainsKey decision) "still not imported"
                finally
                    stop hb
        ]

// ---- History rewrites (T302g) ------------------------------------------------------------------

/// Where a decision's history in git is now, as the host's last sync found it.
let private gitOf (host: Host) (decision: DecisionId) : GitStatus option =
    host.Ledger.Store.Projection.Git.TryFind decision

/// Expires the reflog and prunes what no ref reaches: commits only the reflog kept are gone.
let private expire (p: Place) =
    gitIn p [ "reflog"; "expire"; "--expire=now"; "--all" ] |> ignore
    gitIn p [ "gc"; "-q"; "--prune=now" ] |> ignore

/// Commits everything in a place's workspace.
let private commitAll (p: Place) (message: string) =
    gitIn p [ "add"; "-A" ] |> ignore
    gitIn p [ "commit"; "-q"; "-m"; message ] |> ignore

/// What `lem ledger list --all` prints for a decision.
let private listed (host: Host) (decision: DecisionId) : string =
    LedgerCommand.render true false Set.empty (LedgerService.query host.Ledger LedgerQuery.all)
    |> List.find (fun line -> line.StartsWith(decision.Value, StringComparison.Ordinal))

/// Whether a decision answers a check of its key (what binds an agent).
let private binds (host: Host) (decision: DecisionId) : bool =
    let record =
        match (ok (run host (LedgerService.get host.Ledger decision))).Decision with
        | Some record -> record
        | None -> failtest $"no {decision}"

    (LedgerService.check host.Ledger (CheckQuery.Key(record.Scope, record.Opening.Key))).Decisions
    |> List.exists (fun s -> s.Id = decision)

[<Tests>]
let rewriteTests =
    testList
        "Ledger git history rewrites"
        [
            testCase
                "a reset whose commit left the reflog flags the history missing, never restored, also after a restart"
            <| fun () ->
                let p = repository "ledger-rewrite-reset"
                let opts = options p (Model()) []
                let repo = init opts
                commitAll p "init"
                let host = start opts

                let decision, chain =
                    try
                        let decision = openRepo host repo "retry"
                        settle host decision "a"
                        let chain = chainOf host decision
                        until "the files" (fun () -> files p = pathsOf chain)
                        commitAll p "decisions"
                        sync host |> ignore
                        Expect.equal (gitOf host decision) (Some GitStatus.Present) "present"

                        gitIn p [ "reset"; "-q"; "--hard"; "HEAD~1" ] |> ignore
                        expire p
                        Expect.isTrue (sync host).Read "a new HEAD"

                        match gitOf host decision with
                        | Some(GitStatus.Missing hashes) ->
                            Expect.equal (Set.ofList hashes) (hashesOf chain) "every event is missing"
                        | other -> failtest $"{other}"

                        Expect.stringEnds (listed host decision) " [history missing]" "marked in the list"

                        Expect.exists
                            (ledgerCommand p host (LedgerCommand.Show decision.Value))
                            (fun line -> line.StartsWith("  history missing: ", StringComparison.Ordinal))
                            "explained in show"

                        Expect.isTrue (binds host decision) "a loss is flagged, the decision still stands"
                        decision, chain
                    finally
                        stop host

                Expect.isEmpty (files p) "not restored"
                let host = start opts

                try
                    match gitOf host decision with
                    | Some(GitStatus.Missing hashes) ->
                        Expect.equal (Set.ofList hashes) (hashesOf chain) "still missing after a restart"
                    | other -> failtest $"{other}"

                    handled host decision
                    Expect.isEmpty (files p) "never restored"
                finally
                    stop host

            testCase "a squash that keeps the files changes nothing"
            <| fun () ->
                let p = repository "ledger-rewrite-squash"
                let opts = options p (Model()) []
                let repo = init opts
                commitAll p "init"
                let host = start opts

                try
                    let decision = openRepo host repo "retry"
                    settle host decision "a"
                    until "the files" (fun () -> files p = pathsOf (chainOf host decision))
                    commitAll p "decisions"
                    p.Write("more.txt", "more\n")
                    commitAll p "more"
                    gitIn p [ "reset"; "-q"; "--soft"; "HEAD~2" ] |> ignore
                    commitAll p "squashed"
                    expire p
                    Expect.isTrue (sync host).Read "a new HEAD"
                    Expect.equal (gitOf host decision) (Some GitStatus.Present) "present"

                    Expect.equal
                        (listed host decision)
                        (string (LedgerService.query host.Ledger LedgerQuery.all).Decisions.Head)
                        "no mark"
                finally
                    stop host

            testCase "a force-pull that drops the commit flags the history missing"
            <| fun () ->
                let a, b, repo = clones "ledger-rewrite-force"
                let ha = start (options a (Model()) [])
                let hb = start (options b (Model()) [])

                try
                    let decision = shared (a, ha) (b, hb) repo
                    Expect.equal (gitOf hb decision) (Some GitStatus.Present) "present in b"

                    // a drops the commit and force-pushes; b takes the remote's history.
                    gitIn a [ "reset"; "-q"; "--hard"; "HEAD~1" ] |> ignore
                    gitIn a [ "push"; "-q"; "-f"; "origin"; "main" ] |> ignore
                    gitIn b [ "fetch"; "-q"; "origin" ] |> ignore
                    gitIn b [ "reset"; "-q"; "--hard"; "origin/main" ] |> ignore
                    expire b
                    Expect.isTrue (sync hb).Read "a new HEAD"

                    match gitOf hb decision with
                    | Some(GitStatus.Missing hashes) ->
                        Expect.equal (Set.ofList hashes) (hashesOf (chainOf hb decision)) "every event"
                    | other -> failtest $"{other}"

                    Expect.isEmpty (files b) "not restored"
                finally
                    stop hb
                    stop ha

            testCase "a branch switch is not a loss: elsewhere and not binding, then present again"
            <| fun () ->
                let p = repository "ledger-rewrite-switch"
                let opts = options p (Model()) []
                let repo = init opts
                commitAll p "init"
                let first = (gitIn p [ "rev-parse"; "--abbrev-ref"; "HEAD" ]).Trim()
                let mutable host = start opts

                try
                    gitIn p [ "checkout"; "-q"; "-b"; "feature" ] |> ignore
                    let decision = openRepo host repo "retry"
                    settle host decision "a"
                    let chain = chainOf host decision
                    until "the files" (fun () -> files p = pathsOf chain)
                    commitAll p "decisions"
                    sync host |> ignore
                    Expect.equal (gitOf host decision) (Some GitStatus.Present) "present on feature"
                    Expect.isTrue (binds host decision) "binds on feature"

                    gitIn p [ "checkout"; "-q"; first ] |> ignore
                    Expect.isEmpty (files p) "not on the first branch"
                    Expect.isTrue (sync host).Read "a new HEAD"
                    Expect.equal (gitOf host decision) (Some GitStatus.Elsewhere) "elsewhere"
                    Expect.isFalse (binds host decision) "does not bind here"
                    Expect.stringEnds (listed host decision) " [other branch]" "marked in the list"
                    handled host decision
                    Expect.isEmpty (files p) "not written back"

                    // Still elsewhere after a restart.
                    stop host
                    host <- start opts
                    Expect.equal (gitOf host decision) (Some GitStatus.Elsewhere) "elsewhere after a restart"
                    gitIn p [ "checkout"; "-q"; "feature" ] |> ignore
                    Expect.isTrue (sync host).Read "back"
                    Expect.equal (gitOf host decision) (Some GitStatus.Present) "present again"
                    Expect.isTrue (binds host decision) "binds again"
                finally
                    stop host

            testCase "a deletion on this branch is missing and still binds, not another branch's"
            <| fun () ->
                let p = repository "ledger-rewrite-delete"
                let opts = options p (Model()) []
                let repo = init opts
                commitAll p "init"
                let host = start opts

                try
                    let decision = openRepo host repo "retry"
                    settle host decision "a"
                    let chain = chainOf host decision
                    until "the files" (fun () -> files p = pathsOf chain)
                    commitAll p "decisions"
                    sync host |> ignore
                    Expect.equal (gitOf host decision) (Some GitStatus.Present) "present"

                    // Only HEAD's own history touched the files: no other ref exists.
                    gitIn p ([ "rm"; "-q"; "--" ] @ pathsOf chain) |> ignore
                    gitIn p [ "commit"; "-q"; "-m"; "drop the decisions" ] |> ignore
                    Expect.isTrue (sync host).Read "a new HEAD"

                    match gitOf host decision with
                    | Some(GitStatus.Missing hashes) ->
                        Expect.equal (Set.ofList hashes) (hashesOf chain) "every event is missing"
                    | other -> failtest $"{other}"

                    Expect.isTrue (binds host decision) "a loss is flagged, the decision still stands"
                    Expect.stringEnds (listed host decision) " [history missing]" "marked missing"

                    Expect.isFalse ((listed host decision).Contains "[other branch]") "not another branch's"

                    Expect.contains
                        (ledgerCommand p host (LedgerCommand.Show decision.Value))
                        $"  history missing: {chain.Length} of its events in .lem/ledger are no longer on this branch or any other (history rewritten, or the files deleted here); lem does not write them back"
                        "explained in show"

                    handled host decision
                    Expect.isEmpty (files p) "not restored"
                finally
                    stop host

            testCase "a revert on this branch is missing and still binds"
            <| fun () ->
                let p = repository "ledger-rewrite-revert"
                let opts = options p (Model()) []
                let repo = init opts
                commitAll p "init"
                let host = start opts

                try
                    let decision = openRepo host repo "retry"
                    settle host decision "a"
                    let chain = chainOf host decision
                    until "the files" (fun () -> files p = pathsOf chain)
                    commitAll p "decisions"
                    sync host |> ignore
                    gitIn p [ "revert"; "--no-edit"; "HEAD" ] |> ignore
                    Expect.isTrue (sync host).Read "a new HEAD"

                    match gitOf host decision with
                    | Some(GitStatus.Missing _) -> ()
                    | other -> failtest $"{other}"

                    Expect.isTrue (binds host decision) "still binds"
                    Expect.stringEnds (listed host decision) " [history missing]" "marked missing"
                finally
                    stop host

            testCase "refs that come or go change the status without a new HEAD or new files"
            <| fun () ->
                let p = repository "ledger-rewrite-refs"
                let opts = options p (Model()) []
                let repo = init opts
                commitAll p "init"
                let first = (gitIn p [ "rev-parse"; "--abbrev-ref"; "HEAD" ]).Trim()
                let host = start opts

                try
                    gitIn p [ "checkout"; "-q"; "-b"; "feature" ] |> ignore
                    let decision = openRepo host repo "retry"
                    settle host decision "a"
                    until "the files" (fun () -> files p = pathsOf (chainOf host decision))
                    commitAll p "decisions"
                    let commit = (gitIn p [ "rev-parse"; "HEAD" ]).Trim()
                    gitIn p [ "checkout"; "-q"; first ] |> ignore
                    sync host |> ignore
                    Expect.equal (gitOf host decision) (Some GitStatus.Elsewhere) "elsewhere"

                    // The branch that held the events goes: HEAD and the store stay the same.
                    gitIn p [ "branch"; "-q"; "-D"; "feature" ] |> ignore
                    Expect.isTrue (sync host).Read "the refs changed"

                    match gitOf host decision with
                    | Some(GitStatus.Missing _) -> ()
                    | other -> failtest $"{other}"

                    Expect.isTrue (binds host decision) "a loss still binds"

                    // A new branch keeps the lost commit: elsewhere again.
                    gitIn p [ "branch"; "backup"; commit ] |> ignore
                    Expect.isTrue (sync host).Read "the refs changed again"
                    Expect.equal (gitOf host decision) (Some GitStatus.Elsewhere) "elsewhere again"
                    Expect.isFalse (sync host).Read "nothing changed since"
                finally
                    stop host
        ]

// ---- Anchors over git diffs (T302h) ----------------------------------------------------------------

/// `f.fs` as `a` commits it: twenty lines.
let private code = [ for i in 1..20 -> "let x" + string i + " = " + string i ]

let private textOf (lines: string list) =
    lines |> List.map (fun l -> l + "\n") |> String.concat ""

/// Lines `start` to `start + 2` of `f.fs` as `lines` has it, anchored.
let private spanAt (lines: string list) (start: int) : Anchor =
    Anchor.CodeSpan(
        "f.fs",
        { Start = start; End = start + 2 },
        Anchors.spanDigest (textOf lines.[start - 1 .. start + 1])
    )

/// Where a decision's code span is now (its lines).
let private spanOf (record: DecisionRecord) : Span =
    record.Anchors
    |> List.pick (fun anchor ->
        match anchor with
        | Anchor.CodeSpan(_, span, _) -> Some span
        | _ -> None)

/// The decision's `Reanchored` and `AnchorLost` events.
let private anchorEvents (host: Host) (decision: DecisionId) : DecisionEvent list =
    chainOf host decision
    |> List.map _.Event
    |> List.filter (fun e ->
        match e with
        | DecisionEvent.Reanchored _
        | DecisionEvent.AnchorLost _ -> true
        | _ -> false)

/// `a` settles a repository decision anchored to lines 10-12 of `f.fs`, commits `f.fs` and `.lem/ledger` and
/// pushes; `b` pulls, and a client of `b`'s host reads (the sync a `ledger/list` runs first).
let private anchoredShared (a: Place, ha: Host) (b: Place, hb: Host) (repo: string) : DecisionId =
    a.Write("f.fs", textOf code)

    let caller: LedgerCaller =
        {
            Actor = Actor.Agent "build"
            By = Lem.Machines.Attribution.create "system" "kernel"
            Key = Some "tests/anchored"
        }

    let request =
        { Decisions.request "anchored" with
            Scope = Scope.Repo { Repo = repo; Path = None }
            Anchors = [ spanAt code 10 ]
        }

    let decision =
        (ok (run ha (LedgerService.openDecision ha.Ledger caller request))).Id

    settle ha decision "a"
    until "a's files" (fun () -> files a = pathsOf (chainOf ha decision))
    push a "settle anchored"
    pull b
    run hb hb.SyncLedger
    decision

/// Commits everything in a clone, without pushing.
let private commit (p: Place) (message: string) =
    gitIn p [ "add"; "-A" ] |> ignore
    gitIn p [ "commit"; "-q"; "-m"; message ] |> ignore

[<Tests>]
let anchorTests =
    testList
        "Ledger git anchors"
        [
            testCase "pulls move a span once, and an edit inside it makes the decision stale everywhere"
            <| fun () ->
                let a, b, repo = clones "ledger-anchors-pull"
                let ha = start (options a (Model()) [])
                let hb = start (options b (Model()) [])

                try
                    let decision = anchoredShared (a, ha) (b, hb) repo
                    let pulled = recordOf hb decision
                    Expect.equal pulled.Anchors [ spanAt code 10 ] "the same anchor"
                    Expect.isFalse pulled.Stale "not stale"

                    // `a` inserts five lines above and pushes; `b` pulls and a client reads.
                    let inserted = [ for i in 1..5 -> "// " + string i ] @ code
                    a.Write("f.fs", textOf inserted)
                    push a "insert above"
                    pull b
                    run hb hb.SyncLedger
                    Expect.equal (spanOf (recordOf hb decision)) { Start = 15; End = 17 } "moved to 15-17"
                    Expect.isFalse (recordOf hb decision).Stale "a move is not stale"

                    Expect.equal
                        (anchorEvents hb decision)
                        [ DecisionEvent.Reanchored [ spanAt inserted 15 ] ]
                        "one Reanchored"

                    run hb hb.SyncLedger
                    Expect.equal (anchorEvents hb decision).Length 1 "a read again follows nothing"

                    // `a` edits the span's middle line (11, now 16) and pushes.
                    a.Write("f.fs", textOf (inserted |> List.mapi (fun i l -> if i = 15 then "let x11 = 42" else l)))
                    push a "edit the span"
                    pull b
                    run hb hb.SyncLedger
                    let record = recordOf hb decision
                    Expect.isTrue record.Stale "stale in ledger/get"
                    Expect.equal record.Lost [ spanAt inserted 15 ] "lost"

                    let listed = (LedgerService.query hb.Ledger LedgerQuery.all).Decisions

                    Expect.equal
                        (listed |> List.filter (fun s -> s.Id = decision) |> List.map _.Stale)
                        [ true ]
                        "stale in ledger/list"

                    let staleLines = ledgerCommand b hb (LedgerCommand.List(true, false))
                    Expect.equal staleLines.Length 1 "one decision"
                    Expect.stringContains staleLines.Head "[stale]" "[stale] in lem ledger list --all"
                    Expect.equal (ledgerCommand b hb (LedgerCommand.List(false, true))) staleLines "and in --stale"
                finally
                    stop hb
                    stop ha

            testCase "a commit made outside lem is followed at the next client read"
            <| fun () ->
                let a, b, repo = clones "ledger-anchors-commit"
                let ha = start (options a (Model()) [])
                let hb = start (options b (Model()) [])

                try
                    let decision = anchoredShared (a, ha) (b, hb) repo
                    b.Write("f.fs", textOf ([ "// 1"; "// 2" ] @ code))
                    run hb hb.SyncLedger

                    Expect.equal
                        (spanOf (recordOf hb decision))
                        { Start = 10; End = 12 }
                        "an uncommitted edit: not followed"

                    commit b "insert above"
                    run hb hb.SyncLedger
                    Expect.equal (spanOf (recordOf hb decision)) { Start = 12; End = 14 } "followed once committed"
                finally
                    stop hb
                    stop ha

            testCase "the workspace's first anchored decision is followed over the next commit made outside lem"
            <| fun () ->
                let _, b, repo = clones "ledger-anchors-first"
                let hb = start (options b (Model()) [])

                try
                    b.Write("f.fs", textOf code)
                    commit b "add f.fs"
                    // A turn's start syncs while nothing is anchored; the turn then settles the first decision.
                    run hb hb.SyncLedger

                    let caller: LedgerCaller =
                        {
                            Actor = Actor.Agent "build"
                            By = Lem.Machines.Attribution.create "system" "kernel"
                            Key = Some "tests/first"
                        }

                    let request =
                        { Decisions.request "first" with
                            Scope = Scope.Repo { Repo = repo; Path = None }
                            Anchors = [ spanAt code 10 ]
                        }

                    let decision =
                        (ok (run hb (LedgerService.openDecision hb.Ledger caller request))).Id

                    settle hb decision "a"
                    // The export runs in the background: wait for its files before committing everything.
                    handled hb decision
                    // The person edits the span's middle line and commits outside lem; a client reads.
                    b.Write("f.fs", textOf (code |> List.mapi (fun i l -> if i = 10 then "let x11 = 42" else l)))
                    commit b "edit the span"
                    run hb hb.SyncLedger
                    let record = recordOf hb decision
                    Expect.equal (anchorEvents hb decision) [ DecisionEvent.AnchorLost(spanAt code 10) ] "lost"
                    Expect.isTrue record.Stale "stale"

                    Expect.equal
                        ((LedgerService.query hb.Ledger LedgerQuery.all).Decisions
                         |> List.filter (fun s -> s.Id = decision)
                         |> List.map _.Stale)
                        [ true ]
                        "stale in ledger/list"
                finally
                    stop hb

            testCase "a merge of a branch that moved the span moves it"
            <| fun () ->
                let a, b, repo = clones "ledger-anchors-merge"
                let ha = start (options a (Model()) [])
                let hb = start (options b (Model()) [])

                try
                    let decision = anchoredShared (a, ha) (b, hb) repo
                    gitIn b [ "checkout"; "-q"; "-b"; "side" ] |> ignore
                    b.Write("f.fs", textOf ([ "// 1"; "// 2"; "// 3" ] @ code))
                    commit b "insert above on side"
                    gitIn b [ "checkout"; "-q"; "main" ] |> ignore
                    b.Write("other.txt", "other\n")
                    commit b "another file on main"
                    gitIn b [ "merge"; "-q"; "--no-ff"; "--no-edit"; "side" ] |> ignore
                    run hb hb.SyncLedger
                    Expect.equal (spanOf (recordOf hb decision)) { Start = 13; End = 15 } "moved"
                    Expect.isFalse (recordOf hb decision).Stale "not stale"
                finally
                    stop hb
                    stop ha

            testCase "a switch to a branch that deleted the span and back is never a loss (G1)"
            <| fun () ->
                let a, b, repo = clones "ledger-anchors-switch"
                let ha = start (options a (Model()) [])
                let hb = start (options b (Model()) [])

                try
                    let decision = anchoredShared (a, ha) (b, hb) repo
                    let settledAt = (gitIn b [ "rev-parse"; "HEAD" ]).Trim()
                    // `main` moves on (the baseline with it); a branch from the settled commit deletes the span.
                    b.Write("other.txt", "other\n")
                    commit b "another file on main"
                    run hb hb.SyncLedger
                    gitIn b [ "checkout"; "-q"; "-b"; "gone"; settledAt ] |> ignore

                    b.Write(
                        "f.fs",
                        textOf (
                            code
                            |> List.mapi (fun i l -> i, l)
                            |> List.filter (fun (i, _) -> i < 9 || i > 11)
                            |> List.map snd
                        )
                    )

                    commit b "delete the span"
                    gitIn b [ "checkout"; "-q"; "main" ] |> ignore
                    gitIn b [ "checkout"; "-q"; "gone" ] |> ignore
                    run hb hb.SyncLedger
                    Expect.isFalse (recordOf hb decision).Stale "not stale on the other branch"
                    Expect.isEmpty (anchorEvents hb decision) "nothing lost"

                    gitIn b [ "checkout"; "-q"; "main" ] |> ignore
                    run hb hb.SyncLedger
                    let back = recordOf hb decision
                    Expect.isFalse back.Stale "not stale back on main"
                    Expect.equal back.Anchors [ spanAt code 10 ] "where it was"
                finally
                    stop hb
                    stop ha

            testCase "a decision settled in another clone lines up with this clone's code"
            <| fun () ->
                let a, b, repo = clones "ledger-anchors-import"
                let ha = start (options a (Model()) [])
                let hb = start (options b (Model()) [])

                try
                    a.Write("f.fs", textOf code)
                    push a "add f.fs"
                    pull b
                    // `b` inserts two lines above, committed but not pushed; then `a` settles at its own code.
                    b.Write("f.fs", textOf ([ "// 1"; "// 2" ] @ code))
                    commit b "insert above in b"
                    run hb hb.SyncLedger
                    let decision = anchoredShared (a, ha) (b, hb) repo
                    let record = recordOf hb decision
                    Expect.equal (spanOf record) { Start = 12; End = 14 } "where b has the lines"
                    Expect.isFalse record.Stale "not stale"
                finally
                    stop hb
                    stop ha

            testCase "a host restart between a pull and its sync follows once"
            <| fun () ->
                let a, b, repo = clones "ledger-anchors-restart"
                let ha = start (options a (Model()) [])
                let hb = start (options b (Model()) [])

                let decision =
                    try
                        let decision = anchoredShared (a, ha) (b, hb) repo
                        a.Write("f.fs", textOf ([ "// 1"; "// 2"; "// 3"; "// 4" ] @ code))
                        push a "insert above"
                        pull b
                        decision
                    finally
                        stop hb

                // Followed as the host starts.
                let hb = start (options b (Model()) [])

                try
                    Expect.equal (spanOf (recordOf hb decision)) { Start = 14; End = 16 } "followed at start"
                    run hb hb.SyncLedger
                    Expect.equal (anchorEvents hb decision).Length 1 "once"
                finally
                    stop hb

                let hb = start (options b (Model()) [])

                try
                    run hb hb.SyncLedger
                    Expect.equal (anchorEvents hb decision).Length 1 "still once after another restart"
                    Expect.equal (spanOf (recordOf hb decision)) { Start = 14; End = 16 } "where it is"
                finally
                    stop hb
                    stop ha
        ]
