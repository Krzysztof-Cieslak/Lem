/// A run host on fakes: an in-memory store of payloads (so every event goes through its JSON), in-memory
/// snapshots, a fake clock and programs that count how often each step's work ran. Everything runs
/// inline, in an order fixed by the test's inputs.
module Lem.Runs.Host.Tests.Support

open System
open System.Collections.Generic
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Effects.Fakes
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Store.Fakes
open Lem.Runs
open Lem.Runs.Host

type Env =
    {
        Clock: Clock
        Trace: Trace
        Scope: Scope
    }

    interface IClock with
        member env.Clock = env.Clock

    interface ITrace with
        member env.Trace = env.Trace

    interface IScopeWith<Env> with
        member env.Scope = env.Scope
        member env.WithScope scope = { env with Scope = scope }

    override env.ToString() = $"Env({env.Scope})"

let alice = Attribution.create "user:alice" "tui"
let bob = Attribution.create "user:bob" "web"

let seconds (n: float) = TimeSpan.FromSeconds n

/// How often each step's work ran, by run and step: `r1/a`.
type Counts() =
    let counts = Dictionary<string, int>()

    member _.Add(key: string) =
        lock counts (fun () ->
            counts[key] <-
                (match counts.TryGetValue key with
                 | true, n -> n + 1
                 | _ -> 1))

    member _.Of(key: string) =
        lock counts (fun () ->
            match counts.TryGetValue key with
            | true, n -> n
            | _ -> 0)

    override _.ToString() = "Counts"

type Fixture =
    {
        Env: Env
        Clock: FakeClock
        Store: InMemoryEventLog<Payload>
        Snapshots: InMemorySnapshots
        Programs: RunProgram<Env> list
        Host: RunHost<Env>
    }

    override _.ToString() = "Fixture"

/// Waits for a task that should already have completed (everything here runs inline).
let completed (task: Task<'T>) : 'T =
    if not task.IsCompleted then
        failtest "expected the task to have completed inline"

    task.GetAwaiter().GetResult()

let runIn (env: 'R) (effect: Eff<'R, 'T>) : 'T = completed (Eff.run env effect)

let private host (fixture: Fixture) : RunHost<Env> =
    runIn
        fixture.Env
        (RunHost.create (RunLog.typed fixture.Store.Log) fixture.Snapshots.Store fixture.Programs RunSettings.defaults)

let create (programs: RunProgram<Env> list) : Fixture =
    let clock = FakeClock.Create()
    let trace = TraceCollector clock.Clock

    let fixture =
        {
            Env =
                {
                    Clock = clock.Clock
                    Trace = trace.Trace
                    Scope = Scope.root
                }
            Clock = clock
            Store = InMemoryEventLog<Payload>()
            Snapshots = InMemorySnapshots()
            Programs = programs
            Host = Unchecked.defaultof<RunHost<Env>>
        }

    { fixture with Host = host fixture }

/// Stops the host and starts another on the same stores, as after a crash or an upgrade.
let restart (fixture: Fixture) : Fixture =
    runIn fixture.Env (RunHost.stop fixture.Host)
    { fixture with Host = host fixture }

let send (fixture: Fixture) (run: string) (key: string) (by: Attribution) (command: Command) : Outcome =
    runIn fixture.Env (RunHost.send fixture.Host run (IdempotencyKey key) by command)

let budget (usd: decimal option) (steps: int option) (wall: int64 option) : Budget =
    {
        Usd = usd
        Tokens = None
        Steps = steps
        WallSeconds = wall
    }

let spec (id: string) (kind: string) (limits: Budget) : RunSpec =
    {
        Id = id
        Kind = kind
        Title = id
        Input = Json.Null
        Budget = limits
        Parent = None
        Depth = 0
        MaxDepth = Run.DefaultMaxDepth
    }

let createRun (fixture: Fixture) (run: RunSpec) : Outcome =
    runIn fixture.Env (RunHost.createRun fixture.Host (IdempotencyKey(run.Id + "/create")) alice run)

let state (fixture: Fixture) (run: string) : RunState =
    (runIn fixture.Env (RunHost.state fixture.Host run)).State

let advance (fixture: Fixture) (by: TimeSpan) = fixture.Clock.Advance by

/// A run's events as stored, decoded: `#seq event`.
let lines (fixture: Fixture) (run: string) : string list =
    fixture.Store.Events(Run.stream run)
    |> List.map (EventLog.decode RunLog.schema)
    |> List.map (fun recorded -> "#" + string recorded.Seq + " " + string recorded.Event)

/// A step whose work counts itself, may sleep, and returns its id.
let work
    (counts: Counts)
    (run: string)
    (id: string)
    (sleep: float)
    (charge: decimal)
    : StepHandle<Env> -> Eff<Env, Result<Json, string>> =
    fun handle ->
        eff {
            counts.Add(run + "/" + id)

            if sleep > 0.0 then
                do! Clock.sleep (seconds sleep)

            if charge > 0m then
                do! handle.Charge { Usd = charge; Tokens = 0L; Steps = 0 }

            return Ok(Json.String id)
        }

/// A program of steps run one after another (id, seconds the work sleeps, dollars it charges); the run
/// completes with the last step's output.
let steps (kind: string) (counts: Counts) (plan: (string * float * decimal) list) : RunProgram<Env> =
    RunProgram.create kind (fun context ->
        eff {
            let mutable last = Json.Null
            let mutable failed = None

            for id, sleep, charge in plan do
                if failed.IsNone then
                    match!
                        context.Step
                            (RunProgram.step id "run" id ("sha256:" + id))
                            (work counts context.Run.Id id sleep charge)
                    with
                    | Ok output -> last <- output
                    | Error reason -> failed <- Some reason

            match failed with
            | Some reason -> return ProgramEnd.Fail reason
            | None -> return ProgramEnd.Complete(last, [])
        })
