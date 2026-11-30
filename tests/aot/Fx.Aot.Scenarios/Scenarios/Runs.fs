/// Fx.Runs (T212a, docs/modules/runs.md): the run machine and the JSON of every event and intent: steps,
/// reservations checked with the append, a child with a carved budget reporting back, a raise, the
/// wall clock, recovery and a cancellation.
module Fx.Aot.Scenarios.Runs

open Fx.Contracts
open Fx.Machines
open Fx.Runs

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

let scenarios = [ machine ]
