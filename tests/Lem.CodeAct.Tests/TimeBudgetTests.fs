/// A turn's time budget (T155, `codeact.budget.seconds`): where its time counts from, the notes the model
/// reads, cells and commands capped at what is left, and the turn stopping when the time is up. Turns run
/// on a clock the tests move forward.
module Lem.CodeAct.Tests.TimeBudgetTests

open System
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Effects.Live
open Lem.Machines
open Lem.Prompt
open Lem.Sessions
open Lem.CodeAct
open Lem.CodeAct.Tests.Support

/// The system clock, moved forward when a test says: the session host and the turns read it.
[<Sealed>]
type private Skewed() =
    let mutable offset = TimeSpan.Zero

    member _.Advance(by: TimeSpan) = offset <- offset + by

    member _.Clock: Clock =
        { SystemClock.clock with
            Now = fun () -> SystemClock.clock.Now() + offset
        }

    override _.ToString() = "Skewed"

let private budget (seconds: int) =
    "codeact.budget.seconds", Json.int seconds

/// A fixture with the script kernel on a clock the test moves.
let private skewedWithin
    (name: string)
    (selections: (string * Json) list)
    (body: Skewed -> Fixture -> Task<unit>)
    : unit -> Task =
    fun () ->
        task {
            let clock = Skewed()

            use f =
                createOnClock
                    clock.Clock
                    name
                    selections
                    (localHands (fun _ -> scriptKernel kernelOptions))
                    None
                    (fun _ -> None)

            do! (body clock f).WaitAsync(TimeSpan.FromSeconds 120.0)
        }

let private kickoff (f: Fixture) (text: string) : Task =
    task {
        do! start f "s1"
        do! prompt f "s1" "p1" text
    }

/// Holds the first request, moves the clock forward while it waits, then lets it go: the step's
/// actions and the next boundary see the time moved.
let private laterBy (clock: Skewed) (f: Fixture) (by: TimeSpan) (text: string) : Task =
    task {
        let hold = f.Model.Hold 1
        do! kickoff f text
        do! f.Model.Asked 1
        clock.Advance by
        hold.SetResult()
    }

/// The `timeoutMs` the host gave the journaled host calls of a binding.
let private boundsOf (f: Fixture) (binding: string) : int list =
    journal f "s1"
    |> List.choose (fun r ->
        match r.Event with
        | StepEvent.HostCallStarted call when call.Binding = binding ->
            let at = call.Args.IndexOf "\"timeoutMs\":"

            if at < 0 then
                None
            else
                let digits =
                    call.Args.Substring(at + "\"timeoutMs\":".Length)
                    |> Seq.takeWhile Char.IsAsciiDigit
                    |> Seq.toArray

                Some(int (String digits))
        | _ -> None)

let private stream = Session.stream "s1"

let private sessionItem (seq: int64) (event: Event) : LogItem =
    LogItem.Session(EventRef.create stream seq, event)

let private input (id: int64) (content: InputContent) : Input =
    {
        Id = id
        By = alice
        At = id
        Content = content
    }

let private turnStarted (turn: int) (inputs: int64 list) (at: int64) =
    Event.TurnStarted(turn, inputs, "p", at)

let private turnEnded (turn: int) (result: TurnResult) =
    Event.TurnEnded(turn, TurnEnd.Completed result, 0L)

let private waiting = TurnResult.Waiting([ "j1" ], [], "CI runs")

[<Tests>]
let tests =
    testList
        "time budget"
        [
            test "a turn's time counts from its start, or from the turn it resumes after waiting on jobs" {
                let items =
                    [
                        sessionItem 1L (Event.PromptSteered(input 1L (InputContent.Text "go")))
                        sessionItem 2L (turnStarted 1 [ 1L ] 1_000L)
                        sessionItem 3L (turnEnded 1 waiting)
                        sessionItem 4L (Event.JobNotified(input 4L (InputContent.JobFinished("j1", "exited 0"))))
                        // Only the job's notice: turn 1's work goes on.
                        sessionItem 5L (turnStarted 2 [ 4L ] 9_000L)
                        sessionItem 6L (turnEnded 2 waiting)
                        sessionItem 7L (Event.JobNotified(input 7L (InputContent.JobFinished("j1", "exited 0"))))
                        // Again: still turn 1's.
                        sessionItem 8L (turnStarted 3 [ 7L ] 12_000L)
                        sessionItem 9L (turnEnded 3 (TurnResult.Done("done", [], None)))
                        sessionItem 10L (Event.JobNotified(input 10L (InputContent.JobFinished("j2", "exited 0"))))
                        // A notice after a turn that did not wait: a turn of its own.
                        sessionItem 11L (turnStarted 4 [ 10L ] 20_000L)
                        sessionItem 12L (turnEnded 4 waiting)
                        sessionItem 13L (Event.PromptSteered(input 13L (InputContent.Text "and this")))
                        sessionItem 14L (Event.JobNotified(input 14L (InputContent.JobFinished("j1", "exited 0"))))
                        // A person wrote: the whole budget again.
                        sessionItem 15L (turnStarted 5 [ 13L; 14L ] 30_000L)
                        // Another session's events count for nothing.
                        LogItem.Session(EventRef.create (Session.stream "s2") 1L, turnEnded 5 waiting)
                    ]

                let since turn =
                    TimeBudget.since "s1" turn items |> Option.map _.UnixMicroseconds

                Expect.equal (since 1) (Some 1_000L) "its start"
                Expect.equal (since 2) (Some 1_000L) "resumed after waiting"
                Expect.equal (since 3) (Some 1_000L) "resumed twice"
                Expect.equal (since 4) (Some 20_000L) "a notice after a turn that did not wait"
                Expect.equal (since 5) (Some 30_000L) "a prompt with the notice"
                Expect.equal (since 6) None "no such turn"
            }

            test "a cell runs for what is left, at least a few seconds, and never longer than its timeout" {
                let cap (timeout: int) (left: float option) =
                    TimeBudget.cellTimeoutMs timeout (left |> Option.map (fun (s: float) -> TimeSpan.FromSeconds s))

                Expect.equal (cap 600_000 None) 600_000 "no budget"
                Expect.equal (cap 600_000 (Some 1000.0)) 600_000 "more is left than its timeout"
                Expect.equal (cap 600_000 (Some 300.0)) 300_000 "what is left"
                Expect.equal (cap 600_000 (Some 299.0001)) 299_001 "rounded up"
                Expect.equal (cap 600_000 (Some 2.0)) TimeBudget.MinCellMs "at least the floor"
                Expect.equal (cap 600_000 (Some -30.0)) TimeBudget.MinCellMs "also once the time is up"
                Expect.equal (cap 300 (Some 2.0)) 300 "a shorter timeout stays"

                let command (own: int option) (left: float option) =
                    TimeBudget.commandTimeoutMs own (left |> Option.map (fun (s: float) -> TimeSpan.FromSeconds s))

                Expect.equal (command None None) None "no budget, no timeout"
                Expect.equal (command None (Some 60.0)) (Some 60_000) "what is left"
                Expect.equal (command (Some 1000) (Some 60.0)) (Some 1000) "its own, when shorter"
                Expect.equal (command (Some 120_000) (Some 60.0)) (Some 60_000) "cut to what is left"
            }

            test "little is left at a tenth of the budget, between one and five minutes" {
                let short (budget: float) (left: float) =
                    TimeBudget.isShort (TimeSpan.FromMinutes budget) (TimeSpan.FromSeconds left)

                Expect.isTrue (short 20.0 120.0) "two minutes of twenty"
                Expect.isFalse (short 20.0 121.0) "more"
                Expect.isTrue (short 120.0 300.0) "at most five minutes"
                Expect.isFalse (short 120.0 360.0) "six of two hours"
                Expect.isTrue (short 5.0 60.0) "at least a minute"
                Expect.isFalse (short 5.0 61.0) "more than a minute of five"
            }

            test "durations read in the unit that matters" {
                let says (seconds: float) =
                    TimeBudget.describe (TimeSpan.FromSeconds seconds)

                Expect.equal (says 0.0) "0 s" "nothing"
                Expect.equal (says -5.0) "0 s" "past"
                Expect.equal (says 45.0) "45 s" "seconds"
                Expect.equal (says 59.6) "1 min" "rounded"
                Expect.equal (says 270.0) "4 min 30 s" "minutes and seconds"
                Expect.equal (says 599.5) "10 min" "minutes"
                Expect.equal (says 1199.99) "20 min" "rounded to the minute"
                Expect.equal (says 3570.0) "1 h" "an hour"
                Expect.equal (says 3900.0) "1 h 5 min" "hours and minutes"
                Expect.equal (says 7200.0) "2 h" "hours"
            }

            test "the step's note: the budget and how to plan at first, the time left after, finish when short" {
                let note (budget: float) (left: float) (first: bool) =
                    let block =
                        Instructions.timeLeft (TimeSpan.FromMinutes budget) (TimeSpan.FromSeconds left) first

                    Expect.equal block.Id "note:time" "a note"
                    block.Pieces |> List.map Piece.render |> String.concat ""

                let first = note 20.0 1200.0 true
                Expect.stringStarts first "[Time: this turn has a time budget of 20 min, with 20 min left." "first"
                Expect.stringContains first "background job" "how to plan"
                Expect.isFalse (first.Contains "Finish now") "not short"
                Expect.equal (note 20.0 720.0 false) "[Time: 12 min left of this turn's 20 min.]" "later"

                Expect.equal
                    (note 20.0 90.0 false)
                    $"[Time: 1 min 30 s left of this turn's 20 min. Finish now: end the turn with `await {g}.finish({{ kind: \"done\", … }})`, saying what you did and what is left.]"
                    "short"

                Expect.stringContains (note 1.0 60.0 true) "Finish now" "short from the start"
            }

            testTask "the model is told the budget at the first step and what is left at the next" {
                do!
                    skewedWithin
                        "time-told"
                        [ budget 1200 ]
                        (fun _ f ->
                            task {
                                f.Model.AddAll [ Say.cell "// intent: look\nprint looked"; Say.finish "Looked" ]
                                do! kickoff f "Look"
                                let! ending = Support.ended f "s1" 1
                                Expect.equal (completed ending) (TurnResult.Done("Looked", [], None)) "done"

                                match f.Model.Requests with
                                | [ first; second ] ->
                                    Expect.stringContains
                                        (requestText first)
                                        "[Time: this turn has a time budget of 20 min, with 20 min left."
                                        "the budget"

                                    Expect.stringContains
                                        (requestText second)
                                        "[Time: 20 min left of this turn's 20 min.]"
                                        "what is left"

                                    Expect.isFalse ((requestText second).Contains "Finish now") "plenty left"
                                | other -> failtest $"{other.Length} requests"

                                do! expectReplays f "s1"
                            })
                        ()
            }

            testTask "without a budget, nothing is said about time" {
                do!
                    within
                        "time-none"
                        []
                        (fun f ->
                            task {
                                f.Model.AddAll [ Say.cell "// intent: look\nprint looked"; Say.finish "Looked" ]
                                do! kickoff f "Look"
                                let! _ = Support.ended f "s1" 1

                                for request in f.Model.Requests do
                                    Expect.isFalse ((requestText request).Contains "[Time:") "no note"
                            })
                        ()
            }

            testTask "little time left: a cell's commands get what is left, and the next step says to finish" {
                do!
                    skewedWithin
                        "time-short"
                        [ budget 1200 ]
                        (fun clock f ->
                            task {
                                f.Model.AddAll
                                    [
                                        Say.cell "// intent: run\ncall r = shell.run [\"echo hi\"]\nprint ran"
                                        Say.finish "Ran it"
                                    ]

                                do! laterBy clock f (TimeSpan.FromSeconds 1140.0) "Run it"
                                let! ending = Support.ended f "s1" 1
                                Expect.equal (completed ending) (TurnResult.Done("Ran it", [], None)) "done"

                                match boundsOf f "shell.run" with
                                | [ bound ] ->
                                    Expect.isLessThanOrEqual bound 60_000 "at most what was left"
                                    Expect.isGreaterThan bound 50_000 "about what was left"
                                | other -> failtest $"{other}"

                                Expect.stringContains
                                    (requestText f.Model.Requests[1])
                                    "left of this turn's 20 min. Finish now"
                                    "finish"

                                do! expectReplays f "s1"
                            })
                        ()
            }

            testTask "hybrid's bash runs for at most what is left" {
                do!
                    skewedWithin
                        "time-bash"
                        [ budget 1200; "agent.actionSurface", Json.String "hybrid" ]
                        (fun clock f ->
                            task {
                                f.Model.AddAll
                                    [
                                        Say.tool
                                            "bash"
                                            [ "command", Json.String "echo hi"; "timeoutMs", Json.int 3_600_000 ]
                                        Say.finish "Ran it"
                                    ]

                                do! laterBy clock f (TimeSpan.FromSeconds 900.0) "Run it"
                                let! _ = Support.ended f "s1" 1

                                match boundsOf f "shell.run" with
                                | [ bound ] ->
                                    Expect.isLessThanOrEqual bound 300_000 "at most what was left"
                                    Expect.isGreaterThan bound 290_000 "about what was left"
                                | other -> failtest $"{other}"
                            })
                        ()
            }

            testTask "time up: a cell gets the least it may run, then the turn stops on a question" {
                do!
                    skewedWithin
                        "time-up"
                        [ budget 1200 ]
                        (fun clock f ->
                            task {
                                f.Model.AddAll [ Say.cell "// intent: wait\nsleep" ]
                                do! laterBy clock f (TimeSpan.FromSeconds 1300.0) "Wait"
                                let! ending = Support.ended f "s1" 1
                                Expect.equal (completed ending) (TurnResult.NeedInput [ "q-1-2" ]) "a question"
                                Expect.equal f.Model.Requests.Length 1 "no call once the time is up"

                                let shown = text (receipts f "s1").Head
                                Expect.stringContains shown $"timed out after {TimeBudget.MinCellMs} ms" "the floor"

                                Expect.stringContains
                                    shown
                                    "[The cell's timeout was 5 s, cut to fit the turn's time budget.]"
                                    "says why"

                                let! state = state f "s1"

                                match state.Requests |> List.tryFind (fun r -> r.Request.Id = "q-1-2") with
                                | Some request ->
                                    match Questions.payload.Decode request.Request.Payload with
                                    | Ok question ->
                                        Expect.equal question.Reason "budget" "a budget"

                                        Expect.stringStarts
                                            question.Question
                                            "The turn used its time budget (20 min)."
                                            "says which"
                                    | Error issues -> failtest $"{issues}"
                                | None -> failtest "no question"

                                // An answer starts a turn with the whole budget again.
                                f.Model.AddAll [ Say.finish "Went on" ]
                                let! _ = send f "s1" "answer" (Command.Answer("q-1-2", Json.String "go on"))
                                let! ending = Support.ended f "s1" 2
                                Expect.equal (completed ending) (TurnResult.Done("Went on", [], None)) "done"

                                Expect.stringContains
                                    (requestText (List.last f.Model.Requests))
                                    "[Time: this turn has a time budget of 20 min, with 20 min left."
                                    "the whole budget"

                                do! expectReplays f "s1"
                            })
                        ()
            }
        ]
