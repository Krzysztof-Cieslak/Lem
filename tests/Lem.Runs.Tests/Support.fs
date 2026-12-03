/// A pure driver for the run machine: commands go through `Handle`, `Evolve` and `React` as an actor
/// would run them, on a clock that moves one second per command unless told otherwise.
module Lem.Runs.Tests.Support

open Expecto
open Lem.Contracts
open Lem.Machines
open Lem.Runs

let alice = Attribution.create "user:alice" "tui"
let bob = Attribution.create "user:bob" "web"
let system = Attribution.system "interpreter"

let machine = Run.machine

/// One second, in the machine's microseconds.
let second = 1_000_000L

/// The time the drive starts at: 2026-01-01T00:00:00Z.
let epoch = 1_767_225_600_000_000L

/// A run driven by commands: its state, every event appended, every intent, and what each command
/// came to.
type Drive =
    {
        State: RunState
        Events: Event list
        Intents: Intent list
        /// What the last command came to.
        Last: Result<Event list, Rejection>
        /// The intents of the last command.
        LastIntents: Intent list
        Now: int64
    }

    override this.ToString() = string this.State

let fresh: Drive =
    {
        State = Run.initial
        Events = []
        Intents = []
        Last = Ok []
        LastIntents = []
        Now = epoch
    }

/// Sends a command by someone, one second after the last one.
let send (by: Attribution) (command: Command) (drive: Drive) : Drive =
    let now = drive.Now + second

    match Machine.step machine drive.State { Command = command; By = by; At = now } with
    | Ok step ->
        { drive with
            State = step.State
            Events = drive.Events @ step.Events
            Intents = drive.Intents @ step.Intents
            Last = Ok step.Events
            LastIntents = step.Intents
            Now = now
        }
    | Error rejection ->
        { drive with
            Last = Error rejection
            LastIntents = []
            Now = now
        }

/// Moves the clock.
let wait (seconds: int64) (drive: Drive) : Drive =
    { drive with
        Now = drive.Now + seconds * second
    }

let budget (usd: decimal option) (tokens: int64 option) (steps: int option) (wall: int64 option) : Budget =
    {
        Usd = usd
        Tokens = tokens
        Steps = steps
        WallSeconds = wall
    }

let spend (usd: decimal) (tokens: int64) : Spend =
    {
        Usd = usd
        Tokens = tokens
        Steps = 0
    }

let spec (id: string) (limits: Budget) : RunSpec =
    {
        Id = id
        Kind = "workflow"
        Title = "fix CI"
        Input = Json.Object [ "runId", Json.int 42 ]
        Budget = limits
        Parent = None
        Depth = 0
        MaxDepth = Run.DefaultMaxDepth
    }

let created (limits: Budget) : Drive =
    fresh |> send alice (Command.Create(spec "r1" limits))

/// A run of $10, 1000 tokens, 5 steps and an hour.
let bounded: Drive = created (budget (Some 10m) (Some 1000L) (Some 5) (Some 3600L))

let step (id: string) : StepStart =
    {
        Id = id
        Parent = None
        Kind = "run"
        Label = "step " + id
        Input = "sha256:" + id
        Reserve = Spend.zero
    }

let start (id: string) =
    send system (Command.StartStep(step id))

let reserving (id: string) (reserve: Spend) =
    send system (Command.StartStep { step id with Reserve = reserve })

let charge (id: string) (usd: decimal) (tokens: int64) =
    send system (Command.Charge(id, spend usd tokens))

let finish (id: string) (output: Json) =
    send system (Command.EndStep(id, StepOutcome.Done output))

let child (run: string) (limits: Budget) : ChildSpec =
    {
        Run = run
        Kind = "goal"
        Title = "child " + run
        Input = Json.Null
        Budget = limits
    }

let startChild (id: string) (run: string) (limits: Budget) =
    send system (Command.StartChild({ step id with Kind = "sub" }, child run limits))

/// The events the last command appended, printed.
let appended (drive: Drive) : string list =
    match drive.Last with
    | Ok events -> events |> List.map string
    | Error rejection -> failtest ("rejected: " + string rejection)

/// The code the last command was rejected with.
let rejected (drive: Drive) : string =
    match drive.Last with
    | Ok events -> failtest ("accepted: " + (events |> List.map string |> String.concat "; "))
    | Error rejection -> rejection.Code

let stepOf (id: string) (drive: Drive) : Step =
    match Run.tryStep id drive.State with
    | Some step -> step
    | None -> failtest ("no step " + id)
