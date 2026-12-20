/// The `ledger/*` client protocol over a JSON-RPC connection (in process): who may call what, a
/// person's command keyed by the client's key (a retry gets the first outcome), and subscriptions that
/// resume from a position, send nothing twice, and end on cancel, disconnect and the ledger's stop.
module Lem.Ledger.Host.Tests.ProtocolTests

open System
open System.Collections.Concurrent
open System.Threading
open Expecto
open Lem.Effects
open Lem.Machines
open Lem.Rpc
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

/// The host server's mapping: `client/<client id>/<key>`.
let private clientKey: LedgerProtocol.ClientKey =
    fun by key -> "client/" + by.Via + "/" + key

/// A host serving the ledger protocol to one client (which keeps the `ledger/event` notices it gets).
let private connectWith (h: Harness) (caller: LedgerProtocol.Caller) (notices: ConcurrentQueue<LedgerNotice>) : Peer =
    let limits = ConnectionLimits.frames ConnectionLimits.defaults
    let clientSide, serverSide = InProcess.pair 65536 limits limits

    let server =
        Service.create
            { Name = "host"; Version = "0" }
            (LedgerProtocol.handlers h.Service (LedgerRepoSource.ofId "r1") caller clientKey)

    let client =
        Service.create
            { Name = "tui"; Version = "0" }
            [
                Handler.notification LedgerProtocol.event (fun _ notice -> Eff.ret (notices.Enqueue notice))
            ]

    let accepting = Eff.run h.Env (Rpc.accept server serverSide)
    let peer = wait (Eff.run h.Env (Rpc.connect client [] clientSide))
    wait accepting |> ignore

    match peer with
    | Ok peer -> peer
    | Error e -> failtest (string e)

/// A host serving the ledger protocol to one client that keeps the `ledger/gitStatus` notices it gets (T302g).
let private connectGit (h: Harness) (statuses: ConcurrentQueue<Map<DecisionId, GitStatus>>) : Peer =
    let limits = ConnectionLimits.frames ConnectionLimits.defaults
    let clientSide, serverSide = InProcess.pair 65536 limits limits

    let server =
        Service.create
            { Name = "host"; Version = "0" }
            (LedgerProtocol.handlers
                h.Service
                (LedgerRepoSource.ofId "r1")
                (fun _ -> Ok(Attribution.create alice.User.Value "tui"))
                clientKey)

    let client =
        Service.create
            { Name = "tui"; Version = "0" }
            [
                Handler.notification LedgerProtocol.gitStatus (fun _ status -> Eff.ret (statuses.Enqueue status))
            ]

    let accepting = Eff.run h.Env (Rpc.accept server serverSide)
    let peer = wait (Eff.run h.Env (Rpc.connect client [] clientSide))
    wait accepting |> ignore

    match peer with
    | Ok peer -> peer
    | Error e -> failtest (string e)

let private connect (h: Harness) (caller: LedgerProtocol.Caller) : Peer =
    connectWith h caller (ConcurrentQueue<LedgerNotice>())

let private call (h: Harness) (peer: Peer) (m: Method<'P, 'R, 'E>) (p: 'P) : Result<'R, CallError<'E>> =
    wait (Eff.run h.Env (Rpc.call peer m p))

/// Alice, through the client `tui`: a person, for every method.
let private aliceCalls: LedgerProtocol.Caller =
    fun _ -> Ok(Attribution.create alice.User.Value "tui")

let private settleA (decision: DecisionId) (key: string option) : SettleParams =
    {
        Decision = decision
        Answer = Answer.Choose(Key "a")
        Note = None
        DraftRevision = 0
        Key = key
    }

let private until (what: string) (condition: unit -> bool) =
    let deadline = DateTime.UtcNow.AddSeconds 30.0

    while not (condition ()) do
        if DateTime.UtcNow > deadline then
            failtest ("never: " + what)

        Thread.Sleep 10

/// Waits for a task, naming what it waited for if it does not complete in 30 s.
let private waitOn (what: string) (task: System.Threading.Tasks.Task<'T>) : 'T =
    try
        task.WaitAsync(TimeSpan.FromSeconds 30.0).GetAwaiter().GetResult()
    with :? TimeoutException ->
        failtest ("did not complete in 30 s: " + what)

let private seqs (notices: ConcurrentQueue<LedgerNotice>) =
    notices |> Seq.map (fun n -> n.Event.Decision, n.Seq) |> List.ofSeq

[<Tests>]
let tests =
    testList
        "Ledger protocol"
        [
            test
                "a person's command with the client's key: the same key again, on another connection, gets the first outcome" {
                let h = harness ()
                let decision = (h.Open request).Id
                let first = connect h aliceCalls

                let settled =
                    match call h first LedgerProtocol.settle (settleA decision (Some "settle-1")) with
                    | Ok appended -> appended
                    | other -> failtest (string other)

                Expect.equal settled.Events.Length 1 "settled"
                wait (first.CloseAsync()) |> ignore

                // The client reconnects and sends the request again.
                let second = connect h aliceCalls

                match call h second LedgerProtocol.settle (settleA decision (Some "settle-1")) with
                | Ok again -> Expect.equal again settled "the first outcome"
                | other -> failtest (string other)

                let state = ok (h.Run(LedgerService.get h.Service decision))
                Expect.equal state.Seq (int64 (1 + request.Options.Length + 1)) "one settlement"

                // Another key is another command: refused, the decision is settled.
                match call h second LedgerProtocol.settle (settleA decision (Some "settle-2")) with
                | Error(CallError.Failed(LedgerError.WrongStatus _)) -> ()
                | other -> failtest (string other)
            }

            test "without a key, a second settle is a new command, refused" {
                let h = harness ()
                let decision = (h.Open request).Id
                let peer = connect h aliceCalls

                match call h peer LedgerProtocol.settle (settleA decision None) with
                | Ok _ -> ()
                | other -> failtest (string other)

                match call h peer LedgerProtocol.settle (settleA decision None) with
                | Error(CallError.Failed(LedgerError.WrongStatus _)) -> ()
                | other -> failtest (string other)
            }

            test "promote puts the decision in the host's repository; another repository is refused, typed" {
                let h = harness ()
                let decision = (h.Open request).Id
                let peer = connect h aliceCalls

                let promote repo : PromoteParams =
                    {
                        Decision = decision
                        Repo = repo
                        Path = Some "src"
                        Key = None
                    }

                match call h peer LedgerProtocol.promote (promote (Some "elsewhere")) with
                | Error(CallError.Failed(LedgerError.NotPromotable reason)) ->
                    Expect.stringContains reason "r1" "names the host's repository"
                | other -> failtest (string other)

                let before = ok (h.Run(LedgerService.get h.Service decision))
                Expect.equal before.Decision.Value.Scope request.Scope "not promoted"

                match call h peer LedgerProtocol.promote (promote None) with
                | Ok appended -> Expect.equal appended.Events.Length 1 "promoted"
                | other -> failtest (string other)

                let after = ok (h.Run(LedgerService.get h.Service decision))

                Expect.equal
                    after.Decision.Value.Scope
                    (Scope.Repo { Repo = "r1"; Path = Some "src" })
                    "the host's repository"
            }

            test
                "promote writes the repository's portable id on the first promotion that can succeed; naming the old path promotes to it" {
                let h = harness ()
                let decision = (h.Open request).Id
                let path = "/work/project"
                let mutable written: string option = None
                let mutable ensured = 0

                let repo: LedgerRepoSource<Env> =
                    {
                        // Read at every call, as the host's source reads the file.
                        Known = fun _ -> System.Threading.Tasks.Task.FromResult { Id = written; Aliases = [ path ] }
                        Ensure =
                            fun _ ->
                                task {
                                    ensured <- ensured + 1

                                    if written.IsNone then
                                        written <- Some "r-0123456789abcdef"

                                    return Ok written.Value
                                }
                    }

                let serve (repo: LedgerRepoSource<Env>) =
                    let limits = ConnectionLimits.frames ConnectionLimits.defaults
                    let clientSide, serverSide = InProcess.pair 65536 limits limits

                    let server =
                        Service.create
                            { Name = "host"; Version = "0" }
                            (LedgerProtocol.handlers h.Service repo aliceCalls clientKey)

                    let accepting = Eff.run h.Env (Rpc.accept server serverSide)

                    let peer =
                        match
                            wait (
                                Eff.run
                                    h.Env
                                    (Rpc.connect (Service.create { Name = "tui"; Version = "0" } []) [] clientSide)
                            )
                        with
                        | Ok peer -> peer
                        | Error e -> failtest (string e)

                    wait accepting |> ignore
                    peer

                let peer = serve repo

                let promoteOf which named : PromoteParams =
                    {
                        Decision = which
                        Repo = named
                        Path = None
                        Key = None
                    }

                let promote = promoteOf decision

                match call h peer LedgerProtocol.promote (promote (Some "r-ffffffffffffffff")) with
                | Error(CallError.Failed(LedgerError.NotPromotable reason)) ->
                    Expect.stringContains reason path "names the host's repository"
                | other -> failtest (string other)

                match call h peer LedgerProtocol.promote (promoteOf (DecisionId "d-0000000000000000") None) with
                | Error(CallError.Failed(LedgerError.UnknownDecision _)) -> ()
                | other -> failtest (string other)

                for bad in [ "/src"; "a/../b"; "src/" ] do
                    match call h peer LedgerProtocol.promote { promote None with Path = Some bad } with
                    | Error(CallError.Failed(LedgerError.Invalid _)) -> ()
                    | other -> failtest $"{bad}: {other}"

                Expect.equal (written, ensured) (None, 0) "a promotion that cannot succeed writes no id"

                match call h peer LedgerProtocol.promote (promote (Some path)) with
                | Ok appended ->
                    Expect.equal
                        (appended.Events |> List.map _.Event)
                        [
                            DecisionEvent.Promoted(
                                Scope.Repo
                                    {
                                        Repo = "r-0123456789abcdef"
                                        Path = None
                                    }
                            )
                        ]
                        "to the portable id, never the path"
                | other -> failtest (string other)

                Expect.equal written (Some "r-0123456789abcdef") "written on the first promotion"

                // Known reads the id now: naming it is this repository; promoting again is refused before Ensure.
                match call h peer LedgerProtocol.promote (promote (Some "r-0123456789abcdef")) with
                | Error(CallError.Failed(LedgerError.NotPromotable reason)) ->
                    Expect.stringContains reason "repository decision already" "already promoted"
                | other -> failtest (string other)

                Expect.equal ensured 1 "Ensure ran once"

                // A repository id that cannot be read or written (a malformed .lem/repo.json): Unavailable.
                let broken: LedgerRepoSource<Env> =
                    {
                        Known = Eff.ret { Id = None; Aliases = [ path ] }
                        Ensure = Eff.ret (Error ".lem/repo.json: not JSON")
                    }

                let other = (h.Open { request with Key = Key "other" }).Id

                match call h (serve broken) LedgerProtocol.promote (promoteOf other None) with
                | Error(CallError.Failed(LedgerError.Unavailable reason)) ->
                    Expect.stringContains reason "not JSON" "why"
                | result -> failtest (string result)

                Expect.equal
                    (ok (h.Run(LedgerService.get h.Service other))).Decision.Value.Scope
                    request.Scope
                    "not promoted"
            }
            test "a caller the host refuses a method gets the typed error, and nothing changes" {
                let h = harness ()
                let decision = (h.Open request).Id

                // A viewer: reads, but is not a person who may settle.
                let viewer: LedgerProtocol.Caller =
                    fun context ->
                        if List.contains context.Method LedgerProtocol.people then
                            Error(LedgerError.NotAPerson "user:viewer has no role owner")
                        else
                            Ok(Attribution.create "user:viewer" "web")

                let peer = connect h viewer

                match
                    call
                        h
                        peer
                        LedgerProtocol.list
                        {
                            Scope = None
                            Statuses = []
                            Stale = None
                        }
                with
                | Ok listed -> Expect.equal (listed.Decisions |> List.map _.Id) [ decision ] "reads"
                | other -> failtest (string other)

                for refused in
                    [
                        call h peer LedgerProtocol.settle (settleA decision (Some "k"))
                        call h peer LedgerProtocol.discard { Decision = decision; Key = None }
                        call
                            h
                            peer
                            LedgerProtocol.setWhy
                            {
                                Decision = decision
                                Text = "Because."
                                Key = None
                            }
                        call
                            h
                            peer
                            LedgerProtocol.reopen
                            {
                                Decision = decision
                                Reason = None
                                Key = None
                            }
                    ] do
                    match refused with
                    | Error(CallError.Failed(LedgerError.NotAPerson _)) -> ()
                    | other -> failtest (string other)

                let state = ok (h.Run(LedgerService.get h.Service decision))
                Expect.equal (state.Decision |> Option.map _.Status) (Some DecisionStatus.Open) "still open"
            }

            test "resolveConflict is a person's: lists and get show the conflict, and the resolution settles it" {
                let h = harness ()
                let decision = (h.Open(repoRequest "schema" "Which schema?" None [])).Id
                h.Settle(decision, Answer.Choose(Key "a")) |> ignore
                let events = (ok (h.Run(LedgerService.get h.Service decision))).Seq
                Expect.equal events 4L "opened with two options, settled"

                let store = LedgerService.ledgerStore h.Service

                let local =
                    (wait (store.Read (Lem.Sdk.ScopeQuery.decision decision) Lem.Sdk.LedgerCursor.start 10 none)).Events
                    |> List.map _.Event

                let theirs =
                    Hash.chain
                        (Some local[2].Hash)
                        decision
                        bob.User.Value
                        1_800_000_000_000_000L
                        [
                            DecisionEvent.Settled(
                                {
                                    Answer = Answer.Choose(Key "b")
                                    By = bob.User
                                    Note = None
                                },
                                0
                            )
                        ]

                match wait (store.Append theirs none) with
                | Ok _ -> ()
                | Error e -> failtest (string e)

                let mine, other = local[3].Hash, (List.head theirs).Hash

                let viewer: LedgerProtocol.Caller =
                    fun context ->
                        if List.contains context.Method LedgerProtocol.people then
                            Error(LedgerError.NotAPerson "user:viewer has no role owner")
                        else
                            Ok(Attribution.create "user:viewer" "web")

                let peer = connect h viewer

                let resolve: ResolveConflictParams =
                    {
                        Decision = decision
                        Chosen = other
                        Rejected = [ mine ]
                        Key = Some "resolve-1"
                    }

                match call h peer LedgerProtocol.resolveConflict resolve with
                | Error(CallError.Failed(LedgerError.NotAPerson _)) -> ()
                | other -> failtest (string other)

                match
                    call
                        h
                        peer
                        LedgerProtocol.list
                        {
                            Scope = None
                            Statuses = [ DecisionStatus.Conflicted ]
                            Stale = None
                        }
                with
                | Ok listed ->
                    Expect.equal
                        (listed.Decisions |> List.map (fun s -> s.Id, s.Conflict |> List.map _.Event))
                        [ decision, [ mine; other ] ]
                        "a conflicted summary, with its candidates"
                | other -> failtest (string other)

                match call h peer LedgerProtocol.get { Decision = decision } with
                | Ok { State = state } ->
                    Expect.equal state.Decision.Value.Status DecisionStatus.Conflicted "conflicted"
                    Expect.equal state.Heads.Length 2 "two heads"
                | other -> failtest (string other)

                let owner = connect h aliceCalls

                match
                    call
                        h
                        owner
                        LedgerProtocol.resolveConflict
                        { resolve with
                            Rejected = []
                            Key = Some "resolve-0"
                        }
                with
                | Error(CallError.Failed(LedgerError.Invalid _)) -> ()
                | other -> failtest (string other)

                let resolved =
                    match call h owner LedgerProtocol.resolveConflict resolve with
                    | Ok appended -> appended
                    | other -> failtest (string other)

                Expect.equal
                    (resolved.Events |> List.map _.Event)
                    [ DecisionEvent.ConflictResolved(other, [ mine ], alice.User) ]
                    "resolved"

                match call h owner LedgerProtocol.resolveConflict resolve with
                | Ok again -> Expect.equal again resolved "a retry gets the first outcome"
                | other -> failtest (string other)

                let state = ok (h.Run(LedgerService.get h.Service decision))
                Expect.equal (state.Decision |> Option.map _.Status) (Some DecisionStatus.Settled) "settled"
            }

            test "setWhy is a person's; get shows the effective why and its source" {
                let h = harness ()
                let decision = (h.Open request).Id
                let peer = connect h aliceCalls

                ok (h.Run(LedgerService.draftWhy h.Service agent decision 1 "Backoff wins on cost."))
                |> ignore

                let whyOf () =
                    match call h peer LedgerProtocol.get { Decision = decision } with
                    | Ok { State = state } -> state.Decision |> Option.bind Decision.why
                    | other -> failtest (string other)

                Expect.equal (whyOf () |> Option.map _.Source) (Some WhySource.Draft) "a draft"

                // On the wire: the view's why beside the state, with its source.
                match call h peer LedgerProtocol.get { Decision = decision } with
                | Ok state ->
                    let json = LedgerProtocol.get.Result.Encode state

                    Expect.equal
                        (Lem.Contracts.Json.tryField "why" json
                         |> Option.bind (Lem.Contracts.Json.tryField "source"))
                        (Some(Lem.Contracts.Json.String "draft"))
                        "the source on the wire"
                | other -> failtest (string other)

                match
                    call
                        h
                        peer
                        LedgerProtocol.settle
                        { settleA decision (Some "s") with
                            DraftRevision = 1
                        }
                with
                | Ok _ -> ()
                | other -> failtest (string other)

                Expect.equal (whyOf () |> Option.map _.Source) (Some WhySource.Adopted) "adopted"

                match
                    call
                        h
                        peer
                        LedgerProtocol.setWhy
                        {
                            Decision = decision
                            Text = "Alice's own."
                            Key = Some "why-1"
                        }
                with
                | Ok appended -> Expect.equal appended.Events.Length 1 "why set"
                | other -> failtest (string other)

                Expect.equal
                    (whyOf ())
                    (Some
                        {
                            Text = "Alice's own."
                            Source = WhySource.Person
                            Generation = 0
                        })
                    "a person's why wins"

                Expect.contains LedgerProtocol.people LedgerProtocol.setWhy.Name "owner only"
            }

            test "summaries, get and subscriptions carry where a decision's history in git is (T302g)" {
                let h = harness ()
                let decision = (h.Open request).Id
                let other = (h.Open { request with Key = Key "other" }).Id
                let statuses = ConcurrentQueue<Map<DecisionId, GitStatus>>()
                let peer = connectGit h statuses
                use cancel = new CancellationTokenSource()

                let following =
                    Eff.run
                        { h.Env with
                            Scope = Scope.ofCancellation cancel.Token
                        }
                        (Rpc.call
                            peer
                            LedgerProtocol.subscribe
                            {
                                Decision = Some decision
                                After = Map.empty
                            })

                until "the first status" (fun () -> statuses.Count = 1)
                Expect.equal (Seq.head statuses) Map.empty "nothing in git yet"

                WorkingStore.setGit h.Store (Map.ofList [ decision, GitStatus.Elsewhere; other, GitStatus.Present ])
                until "the change" (fun () -> statuses.Count = 2)

                Expect.equal
                    (Seq.last statuses)
                    (Map.ofList [ decision, GitStatus.Elsewhere ])
                    "the subscription's decision only"

                // Another decision's change sends nothing.
                WorkingStore.setGit h.Store (Map.ofList [ decision, GitStatus.Elsewhere; other, GitStatus.Missing [] ])
                Thread.Sleep 200
                Expect.equal statuses.Count 2 "nothing new for this subscription"

                match call h peer LedgerProtocol.get { Decision = decision } with
                | Ok view ->
                    Expect.equal view.Git (Some GitStatus.Elsewhere) "get carries it"

                    Expect.equal
                        (Lem.Contracts.Json.tryField "git" (LedgerProtocol.get.Result.Encode view)
                         |> Option.bind (Lem.Contracts.Json.tryField "status"))
                        (Some(Lem.Contracts.Json.String "elsewhere"))
                        "on the wire"
                | other -> failtest (string other)

                match
                    call
                        h
                        peer
                        LedgerProtocol.list
                        {
                            Scope = None
                            Statuses = []
                            Stale = None
                        }
                with
                | Ok listed ->
                    Expect.equal
                        (listed.Decisions |> List.map (fun s -> s.Id, s.Git))
                        ([ decision, Some GitStatus.Elsewhere; other, Some(GitStatus.Missing []) ]
                         |> List.sortBy fst)
                        "summaries carry it"
                | other -> failtest (string other)

                cancel.Cancel()

                match
                    (try
                        Some(waitOn "the cancelled subscription" following)
                     with :? OperationCanceledException ->
                         None)
                with
                | Some(Ok position) -> failtest $"ended with {position}"
                | _ -> ()
            }

            test
                "subscribe replays, streams without duplicates, resumes after a position, and ends on cancel and disconnect" {
                let h = harness ()
                let decision = (h.Open request).Id
                let opened = int64 (1 + request.Options.Length)
                let idle = h.Log.Waiting
                let notices = ConcurrentQueue<LedgerNotice>()
                let peer = connectWith h aliceCalls notices
                use cancel = new CancellationTokenSource()

                let following =
                    Eff.run
                        { h.Env with
                            Scope = Scope.ofCancellation cancel.Token
                        }
                        (Rpc.call peer LedgerProtocol.subscribe { Decision = None; After = Map.empty })

                until "replayed" (fun () -> int64 notices.Count = opened)
                until "waiting for more" (fun () -> h.Log.Waiting > idle)

                ok (
                    call h peer LedgerProtocol.settle (settleA decision None)
                    |> Result.mapError string
                    |> Result.mapError LedgerError.Invalid
                )
                |> ignore

                until "the settlement" (fun () -> int64 notices.Count = opened + 1L)
                Thread.Sleep 100

                Expect.equal (seqs notices) [ for sq in 1L .. opened + 1L -> decision, sq ] "each event once, in order"

                // Cancelled: the request ends with the cancelled error, and the watch stops waiting.
                cancel.Cancel()

                // The client's call ends with the cancellation (as an exception or the cancelled error).
                match
                    (try
                        Some(waitOn "the cancelled subscription" following)
                     with :? OperationCanceledException ->
                         None)
                with
                | Some(Ok position) -> failtest $"ended with {position}"
                | _ -> ()

                until "the watch ended on cancel" (fun () -> h.Log.Waiting = idle)

                // Resumed after the second event: only the events after it.
                let resumed = ConcurrentQueue<LedgerNotice>()
                let again = connectWith h aliceCalls resumed

                Eff.run
                    h.Env
                    (Rpc.call
                        again
                        LedgerProtocol.subscribe
                        {
                            Decision = Some decision
                            After = Map.ofList [ decision, 2L ]
                        })
                |> ignore

                until "resumed" (fun () -> int64 resumed.Count = opened + 1L - 2L)
                until "waiting again" (fun () -> h.Log.Waiting > idle)
                Thread.Sleep 100
                Expect.equal (seqs resumed) [ for sq in 3L .. opened + 1L -> decision, sq ] "no gap, no duplicate"

                // The connection ends: so does the watch.
                waitOn "closing" (again.CloseAsync()) |> ignore
                until "the watch ended on disconnect" (fun () -> h.Log.Waiting = idle)
            }

            test "subscriptions cancelled again and again on one connection each end, and leave nothing waiting" {
                let h = harness ()
                let decision = (h.Open request).Id
                let opened = int64 (1 + request.Options.Length)
                let idle = h.Log.Waiting
                let notices = ConcurrentQueue<LedgerNotice>()
                let peer = connectWith h aliceCalls notices

                for round in 1..20 do
                    use cancel = new CancellationTokenSource()

                    let following =
                        Eff.run
                            { h.Env with
                                Scope = Scope.ofCancellation cancel.Token
                            }
                            (Rpc.call
                                peer
                                LedgerProtocol.subscribe
                                {
                                    Decision = Some decision
                                    After = Map.ofList [ decision, opened ]
                                })

                    until $"round {round}: waiting" (fun () -> h.Log.Waiting > idle)
                    cancel.Cancel()

                    match
                        (try
                            Some(waitOn "the cancelled subscription" following)
                         with :? OperationCanceledException ->
                             None)
                    with
                    | Some(Ok position) -> failtest $"ended with {position}"
                    | _ -> ()

                    until $"round {round}: ended" (fun () -> h.Log.Waiting = idle)

                Expect.isEmpty notices "nothing after the position"

                match
                    call
                        h
                        peer
                        LedgerProtocol.list
                        {
                            Scope = None
                            Statuses = []
                            Stale = None
                        }
                with
                | Ok listed -> Expect.equal listed.Decisions.Length 1 "the connection still answers"
                | other -> failtest (string other)
            }

            test "the ledger's stop ends a subscription with the position past the last event sent" {
                let h = harness ()
                let decision = (h.Open request).Id
                let opened = int64 (1 + request.Options.Length)
                let idle = h.Log.Waiting
                let notices = ConcurrentQueue<LedgerNotice>()
                let peer = connectWith h aliceCalls notices

                let following =
                    Eff.run h.Env (Rpc.call peer LedgerProtocol.subscribe { Decision = None; After = Map.empty })

                until "replayed" (fun () -> int64 notices.Count = opened)
                until "waiting" (fun () -> h.Log.Waiting > idle)
                h.Run(LedgerService.stop h.Service)

                match wait following with
                | Ok position -> Expect.equal position (Map.ofList [ decision, opened ]) "where to resume"
                | Error e -> failtest (string e)

                until "the watch ended" (fun () -> h.Log.Waiting = idle)
            }

            test "reads (list, get, query, workspace) bring the ledger up to date first; people's commands do not" {
                let h = harness ()
                let decision = (h.Open request).Id
                let mutable synced = 0

                let sync: Eff<Env, unit> =
                    fun _ ->
                        Interlocked.Increment &synced |> ignore
                        System.Threading.Tasks.Task.FromResult()

                let here: LedgerWorkspace =
                    {
                        Git = true
                        Branch = Some "main"
                        Head = Some "abc"
                        Uncommitted = [ decision ]
                    }

                let limits = ConnectionLimits.frames ConnectionLimits.defaults
                let clientSide, serverSide = InProcess.pair 65536 limits limits

                let server =
                    Service.create
                        { Name = "host"; Version = "0" }
                        (LedgerProtocol.handlersWith
                            sync
                            (Eff.ret here)
                            h.Service
                            (LedgerRepoSource.ofId "r1")
                            aliceCalls
                            clientKey)

                let client = Service.create { Name = "tui"; Version = "0" } []
                let accepting = Eff.run h.Env (Rpc.accept server serverSide)

                let peer =
                    match wait (Eff.run h.Env (Rpc.connect client [] clientSide)) with
                    | Ok peer -> peer
                    | Error e -> failtest (string e)

                wait accepting |> ignore

                call
                    h
                    peer
                    LedgerProtocol.list
                    {
                        Scope = None
                        Statuses = []
                        Stale = None
                    }
                |> Result.isOk
                |> fun ok -> Expect.isTrue ok "list"

                call h peer LedgerProtocol.get { Decision = decision }
                |> Result.isOk
                |> fun ok -> Expect.isTrue ok "get"

                call h peer LedgerProtocol.query LedgerQuery.all
                |> Result.isOk
                |> fun ok -> Expect.isTrue ok "query"

                Expect.equal (call h peer LedgerProtocol.workspace ()) (Ok here) "workspace"
                Expect.equal synced 4 "each read synced"

                call h peer LedgerProtocol.settle (settleA decision None)
                |> Result.isOk
                |> fun ok -> Expect.isTrue ok "settle"

                Expect.equal synced 4 "a command did not"
            }
        ]
