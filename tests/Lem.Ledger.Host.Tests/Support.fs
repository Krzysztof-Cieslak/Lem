/// The environment the ledger service runs in during tests, and helpers.
module Lem.Ledger.Host.Tests.Support

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Lem.Effects
open Lem.Effects.Fakes
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Ledger
open Lem.Ledger.Host

type Env =
    {
        Clock: Clock
        Trace: Trace
        Scope: Lem.Effects.Scope
    }

    interface IClock with
        member env.Clock = env.Clock

    interface ITrace with
        member env.Trace = env.Trace

    interface IScopeWith<Env> with
        member env.Scope = env.Scope
        member env.WithScope scope = { env with Scope = scope }

    override env.ToString() = "Env(" + string env.Scope + ")"

type Fakes =
    {
        Env: Env
        Clock: FakeClock
        /// What the code under test traced.
        Traces: TraceCollector
    }

    override _.ToString() = "Fakes"

let fakes () : Fakes =
    let clock = FakeClock.Create()
    let traces = TraceCollector clock.Clock

    {
        Env =
            {
                Clock = clock.Clock
                Trace = traces.Trace
                Scope = Lem.Effects.Scope.root
            }
        Clock = clock
        Traces = traces
    }

/// Waits for a task, failing the test after 30 s; a failed task rethrows its exception.
let wait (task: Task<'T>) : 'T =
    try
        task.WaitAsync(TimeSpan.FromSeconds 30.0).GetAwaiter().GetResult()
    with :? TimeoutException ->
        failtest "the task did not complete in 30 s"

let runIn (env: 'R) (effect: Eff<'R, 'T>) : 'T = wait (Eff.run env effect)

let none = CancellationToken.None

let ok (result: Result<'T, LedgerError>) : 'T =
    match result with
    | Ok value -> value
    | Error e -> failtest (string e)

let error (result: Result<'T, LedgerError>) : LedgerError =
    match result with
    | Ok value -> failtest ("expected an error, got " + string value)
    | Error e -> e

/// The working store's id in the tests.
let storeId = "host"

let alice: Person =
    {
        User = UserId "user:alice"
        Via = "tui"
        Key = None
    }

let bob: Person =
    {
        User = UserId "user:bob"
        Via = "web"
        Key = None
    }

/// The build agent, working for alice.
let agent: LedgerCaller =
    {
        Actor = Actor.Agent "build"
        By = Attribution.create "user:alice" "kernel"
        Key = None
    }

let optionA: Opt =
    {
        Key = Key "a"
        Title = "Retry with backoff"
        Body = Some "Exponential, capped at 30 s."
        Preview = None
    }

let optionB: Opt =
    {
        Key = Key "b"
        Title = "Fail fast"
        Body = None
        Preview = None
    }

/// A session decision with two options, asked from a turn.
let request: OpenRequest =
    {
        Key = Key "retry-policy"
        Question = "How should billing retry failed charges?"
        Context = "Charges fail transiently about 1% of the time."
        Response = Response.OneOf
        Scope = Scope.Session "s1"
        Anchors = [ Anchor.PathGlob "src/billing/**"; Anchor.Topic "billing" ]
        Origin = Origin.Session("s1", Some "turn-3")
        Options = [ optionA; optionB ]
        Criteria = []
    }

/// A repository decision about a path prefix.
let repoRequest (key: string) (question: string) (path: string option) (anchors: Anchor list) : OpenRequest =
    { request with
        Key = Key key
        Question = question
        Scope = Scope.Repo { Repo = "r1"; Path = path }
        Anchors = anchors
        Origin = Origin.Direct
    }

let idOf (request: OpenRequest) : DecisionId =
    Hash.decisionId request.Scope request.Key

/// A ledger service on a working store over a log.
type Harness =
    {
        Fakes: Fakes
        Log: InMemoryEventLog<Payload>
        Store: WorkingStore
        Service: LedgerService<Env>
    }

    member this.Env = this.Fakes.Env
    member this.Run(effect: Eff<Env, 'T>) : 'T = runIn this.Env effect

    member this.Open(request: OpenRequest) : DecisionRecord =
        ok (this.Run(LedgerService.openDecision this.Service agent request))

    member this.Settle(decision: DecisionId, answer: Answer) =
        ok (this.Run(LedgerService.settle this.Service alice decision answer None 0))

    override _.ToString() = "Harness"

let startOn (fakes: Fakes) (log: InMemoryEventLog<Payload>) : Harness =
    let store = runIn fakes.Env (WorkingStore.start storeId log.Log)

    {
        Fakes = fakes
        Log = log
        Store = store
        Service = runIn fakes.Env (LedgerService.start (LedgerSettings.create store))
    }

let harness () : Harness =
    startOn (fakes ()) (InMemoryEventLog<Payload>())

/// A new log with the commits of another that `keep` keeps (a prefix of each stream): what a host finds when it
/// starts again after a crash lost the rest.
let copyWhere
    (keep: StreamId -> Recorded<Payload> -> bool)
    (log: InMemoryEventLog<Payload>)
    : InMemoryEventLog<Payload> =
    let copy = InMemoryEventLog<Payload>()

    for stream in log.Streams do
        let commits =
            log.Events stream
            |> List.filter (keep stream)
            |> List.fold
                (fun (commits: Recorded<Payload> list list) recorded ->
                    match commits with
                    | (last :: _ as commit) :: rest when last.Meta.Key = recorded.Meta.Key ->
                        (recorded :: commit) :: rest
                    | _ -> [ recorded ] :: commits)
                []
            |> List.rev
            |> List.map List.rev

        for commit in commits do
            let first = List.head commit

            match
                wait (
                    copy.Log.Append
                        stream
                        (first.Seq - 1L)
                        first.Meta
                        (commit |> List.map _.Event)
                        CancellationToken.None
                )
            with
            | Ok _ -> ()
            | Error e -> failtest (string e)

    copy

/// A new log with the same commits as another: what a host finds when it starts again (no waiters or
/// subscriptions of the old one).
let copyOf (log: InMemoryEventLog<Payload>) : InMemoryEventLog<Payload> = copyWhere (fun _ _ -> true) log

/// Stops a harness's service and starts another on the same log: a host restart.
let restart (h: Harness) : Harness =
    h.Run(LedgerService.stop h.Service)
    startOn h.Fakes h.Log

/// The repository root.
let root =
    let rec up (dir: DirectoryInfo | null) =
        match dir with
        | null -> failwith ("no Lem.slnx above " + AppContext.BaseDirectory)
        | dir when File.Exists(Path.Combine(dir.FullName, "Lem.slnx")) -> dir.FullName
        | dir -> up dir.Parent

    up (DirectoryInfo AppContext.BaseDirectory)
