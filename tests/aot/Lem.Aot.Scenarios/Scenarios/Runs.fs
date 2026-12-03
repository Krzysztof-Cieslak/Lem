/// Lem.Runs (T212a, docs/modules/runs.md): the run machine and the JSON of every event and intent: steps,
/// reservations checked with the append, a child with a carved budget reporting back, a raise, the
/// wall clock, recovery and a cancellation.
module Lem.Aot.Scenarios.Runs

open Lem.Contracts
open Lem.Effects
open Lem.Effects.Fakes
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Store.Fakes
open Lem.Runs
open Lem.Runs.Host

let private alice = Attribution.create "user:alice" "tui"
let private system = Attribution.system "interpreter"
let private epoch = 1_767_225_600_000_000L
let private second = 1_000_000L

let private step (id: string) (reserve: Spend) : StepStart =
    {
        Id = id
        Parent = None
        Kind = "run"
        Label = id
        Input = "sha256:" + id
        Reserve = reserve
    }

/// The pure machine: commands through Handle, Evolve and React, every event and intent through its JSON.
let private machine =
    Scenario.lines "runs-machine" (fun () ->
        let lines = ResizeArray<string>()
        let mutable state = Run.machine.Initial
        let mutable now = epoch

        let send (by: Attribution) (command: Command) =
            now <- now + second

            match Machine.step Run.machine state { Command = command; By = by; At = now } with
            | Error rejection -> lines.Add $"{command} -> {rejection.Code}"
            | Ok step ->
                state <- step.State

                for event in step.Events do
                    let json = Json.serializeCanonical (Codecs.event.Encode event)

                    match Codec.decodeText Codecs.event json with
                    | Ok read when read = event -> lines.Add json
                    | Ok read -> lines.Add $"MISMATCH {read}"
                    | Error issues -> lines.Add(Issue.render issues)

                for intent in step.Intents do
                    lines.Add("  -> " + Json.serializeCanonical (Codecs.intent.Encode intent))

        let dollars (usd: decimal) : Spend = { Usd = usd; Tokens = 0L; Steps = 0 }

        send
            alice
            (Command.Create
                {
                    Id = "r1"
                    Kind = "workflow"
                    Title = "aot"
                    Input = Json.Null
                    Budget =
                        {
                            Usd = Some 10m
                            Tokens = Some 1000L
                            Steps = None
                            WallSeconds = Some 3600L
                        }
                    Parent = None
                    Depth = 0
                    MaxDepth = 2
                })

        send system (Command.StartStep(step "a" (dollars 6m)))
        send system (Command.StartStep(step "b" (dollars 6m)))
        send system (Command.Charge("a", { Usd = 2.5m; Tokens = 120L; Steps = 0 }))
        send system (Command.EndStep("a", StepOutcome.Done(Json.String "ok")))
        send system (Command.StartStep(step "a" Spend.zero))
        send alice (Command.ExtendBudget({ Budget.unlimited with Usd = Some 5m }, Some "grant-1"))

        send
            system
            (Command.StartChild(
                { step "fix" Spend.zero with
                    Kind = "sub"
                },
                {
                    Run = "r2"
                    Kind = "goal"
                    Title = "fix"
                    Input = Json.Null
                    Budget = { Budget.unlimited with Usd = Some 4m }
                }
            ))

        send system (Command.ChildEnded("fix", "r2", RunEnd.Complete(Json.Bool true, []), dollars 3m))
        send system (Command.StartStep(step "c" Spend.zero))
        lines.Add("recover: " + (Run.recover state |> List.map string |> String.concat "; "))
        send system Command.Recover
        now <- now + 3600L * second
        send system Command.ExpireWall
        send alice (Command.Cancel "done here")
        lines.Add("state: " + Json.serializeCanonical (Codecs.state.Encode state))
        List.ofSeq lines)

type private Env =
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

    override _.ToString() = "Env"

/// Runs on a host: a program whose second step sleeps, a restart in the middle of it (the step is in
/// doubt and runs again, the first one answers from the log), a child with a carved budget, and the
/// replay of the finished run from its log.
let private host =
    // On a thread-pool thread: FakeClock.Advance needs one (on linux-musl Native AOT the main thread never
    // runs continuations inline; see AGENTS.md, "Behaviour that differs under Native AOT").
    Scenario.lines "runs-host" (fun () ->
        System.Threading.Tasks.Task
            .Run<string list>(fun () ->
                let lines = ResizeArray<string>()
                let clock = FakeClock.Create()
                let trace = TraceCollector clock.Clock

                let env =
                    {
                        Clock = clock.Clock
                        Trace = trace.Trace
                        Scope = Scope.root
                    }

                let run (effect: Eff<Env, 'T>) : 'T =
                    (Eff.run env effect).GetAwaiter().GetResult()

                let store = InMemoryEventLog<Payload>()
                let snapshots = InMemorySnapshots()
                let worked = ResizeArray<string>()

                let step (context: RunContext<Env>) (id: string) (sleep: float) =
                    context.Step (RunProgram.step id "run" id ("sha256:" + id)) (fun handle ->
                        eff {
                            worked.Add(context.Run.Id + "/" + id + "#" + string handle.Attempt)

                            if sleep > 0.0 then
                                do! Clock.sleep (System.TimeSpan.FromSeconds sleep)

                            do! handle.Charge { Usd = 0.5m; Tokens = 10L; Steps = 0 }
                            return Ok(Json.String id)
                        })

                let pipeline =
                    RunProgram.create "pipeline" (fun context ->
                        eff {
                            let! _ = step context "a" 0.0
                            let! b = step context "b" 10.0

                            let! child =
                                context.Child
                                    (RunProgram.step "c" "sub" "c" "sha256:c")
                                    {
                                        Run = context.Run.Id + "-c"
                                        Kind = "leaf"
                                        Title = "c"
                                        Input = Json.Null
                                        Budget = { Budget.unlimited with Usd = Some 2m }
                                    }

                            match b, child with
                            | Ok output, RunEnd.Complete _ -> return ProgramEnd.Complete(output, [])
                            | _ -> return ProgramEnd.Fail "no"
                        })

                let leaf =
                    RunProgram.create "leaf" (fun context ->
                        eff {
                            let! x = step context "x" 0.0

                            match x with
                            | Ok output -> return ProgramEnd.Complete(output, [])
                            | Error reason -> return ProgramEnd.Fail reason
                        })

                let start () =
                    run (
                        RunHost.create
                            (RunLog.typed store.Log)
                            snapshots.Store
                            [ pipeline; leaf ]
                            RunSettings.defaults
                    )

                let first = start ()

                let created =
                    run (
                        RunHost.createRun
                            first
                            (IdempotencyKey "r1/create")
                            (Attribution.create "user:alice" "tui")
                            {
                                Id = "r1"
                                Kind = "pipeline"
                                Title = "aot"
                                Input = Json.Null
                                Budget = { Budget.unlimited with Usd = Some 10m }
                                Parent = None
                                Depth = 0
                                MaxDepth = 2
                            }
                    )

                lines.Add("created: " + string created)
                run (RunHost.stop first)
                let second = start ()
                lines.Add("after restart: " + string (run (RunHost.state second "r1")).State.Status)
                clock.Advance(System.TimeSpan.FromSeconds 10.0)

                for id in [ "r1"; "r1-c" ] do
                    for recorded in store.Events(Run.stream id) |> List.map (EventLog.decode RunLog.schema) do
                        lines.Add(
                            string recorded.Seq
                            + " "
                            + Json.serializeCanonical (Codecs.event.Encode recorded.Event)
                        )

                lines.Add("worked: " + String.concat ", " worked)
                let final = (run (RunHost.state second "r1")).State

                lines.Add(
                    "replay: "
                    + (match run (RunReplay.check pipeline final) with
                       | Ok ended -> "matched, " + string ended
                       | Error divergence -> "diverged, " + string divergence)
                )

                run (RunHost.stop second)
                List.ofSeq lines)
            .GetAwaiter()
            .GetResult())

let scenarios = [ machine; host ]
