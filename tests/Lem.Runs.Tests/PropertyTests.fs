/// Properties of the run machine over random scripts: the state is the fold of the log, the log and the
/// state survive their JSON, and the budget's guarantees hold after every command.
module Lem.Runs.Tests.PropertyTests

open Expecto
open Lem.Contracts
open Lem.Machines
open Lem.Runs
open Lem.Runs.Tests.Support

/// What a script does; numbers pick among what the state offers, so most commands mean something.
type Act =
    | Starting of step: int * parent: int * usd: int * tokens: int
    | Carving of step: int * usd: int * steps: int * wall: int
    | Charging of step: int * usd: int * tokens: int
    | Waiting of step: int
    | Unwaiting of step: int
    | Ending of step: int * outcome: int
    | ChildEnding of step: int * outcome: int * usd: int
    | Recovering
    | Pausing
    | Resuming
    | Sticking
    | Blocking
    | Extending of usd: int * tokens: int * steps: int * wall: int
    | Expiring
    | Completing
    | Failing
    | Cancelling
    | Passing of seconds: int

let private pick (items: 'T list) (n: int) : 'T option =
    if items.IsEmpty then
        None
    else
        Some(List.item ((n % items.Length + items.Length) % items.Length) items)

let private small (n: int) = (n % 8 + 8) % 8

let private dollars (n: int) = decimal (small n) / 4m

let private stepIds = [ "a"; "b"; "c"; "d"; "e"; "f" ]

/// The command an act means in a state, if any.
let private command (drive: Drive) (act: Act) : (Attribution * Command) option =
    let state = drive.State
    let ids = state.Steps |> List.map _.Id

    match act with
    | Starting(n, parent, usd, tokens) ->
        let id = (pick stepIds n).Value

        Some(
            system,
            Command.StartStep
                { step id with
                    Parent =
                        (if parent % 3 = 0 then
                             pick (ids |> List.filter ((<>) id)) parent
                         else
                             None)
                    Reserve = spend (dollars usd) (int64 (small tokens * 50))
                }
        )
    | Carving(n, usd, steps, wall) ->
        let id = (pick stepIds n).Value

        Some(
            system,
            Command.StartChild(
                { step id with Kind = "sub" },
                child
                    ("child-" + id + "-" + string state.Seq)
                    (budget
                        (if usd % 2 = 0 then Some(dollars usd) else None)
                        None
                        (if steps % 2 = 0 then Some(small steps) else None)
                        (if wall % 2 = 0 then
                             Some(int64 (small wall * 100))
                         else
                             None))
            )
        )
    | Charging(n, usd, tokens) ->
        pick ids n
        |> Option.map (fun id -> system, Command.Charge(id, spend (dollars usd) (int64 (small tokens * 100))))
    | Waiting n -> pick ids n |> Option.map (fun id -> system, Command.WaitStep(id, "gate"))
    | Unwaiting n -> pick ids n |> Option.map (fun id -> system, Command.ResumeStep id)
    | Ending(n, outcome) ->
        let ended =
            match small outcome % 3 with
            | 0 -> StepOutcome.Done(Json.int outcome)
            | 1 -> StepOutcome.Failed "no"
            | _ -> StepOutcome.Skipped "not needed"

        pick ids n |> Option.map (fun id -> system, Command.EndStep(id, ended))
    | ChildEnding(n, outcome, usd) ->
        let children =
            state.Steps
            |> List.choose (fun step -> step.Child |> Option.map (fun child -> step.Id, child.Run))

        let ended =
            match small outcome % 4 with
            | 0 -> RunEnd.Complete(Json.String "ok", [])
            | 1 -> RunEnd.Failed "no"
            | 2 ->
                RunEnd.Impossible
                    [
                        {
                            Kind = "check"
                            Summary = "cannot"
                            Detail = Json.Null
                        }
                    ]
            | _ -> RunEnd.Cancelled "stop"

        pick children n
        |> Option.map (fun (id, run) ->
            system,
            Command.ChildEnded(
                id,
                run,
                ended,
                { spend (dollars usd) 10L with
                    Steps = 1
                }
            ))
    | Recovering -> Some(system, Command.Recover)
    | Pausing -> Some(alice, Command.Pause "pause")
    | Resuming -> Some(bob, Command.Resume)
    | Sticking -> Some(system, Command.Stick "same failing checks")
    | Blocking -> Some(system, Command.Block [ "d1" ])
    | Extending(usd, tokens, steps, wall) ->
        Some(
            bob,
            Command.ExtendBudget(
                budget
                    (Some(dollars usd))
                    (Some(int64 (small tokens * 100)))
                    (Some(small steps))
                    (Some(int64 (small wall * 600))),
                Some "grant"
            )
        )
    | Expiring -> Some(system, Command.ExpireWall)
    | Completing -> Some(system, Command.Complete(Json.String "ok", []))
    | Failing -> Some(system, Command.Fail "no")
    | Cancelling -> Some(alice, Command.Cancel "stop")
    | Passing _ -> None

let private roundTrip (codec: Codec<'T>) (value: 'T) : 'T =
    match Codec.decodeText codec (Codec.encodeText codec value) with
    | Ok decoded -> decoded
    | Error issues -> failtest (Issue.render issues)

let private sum (spends: Spend list) =
    spends |> List.fold Spend.add Spend.zero

let private within (limit: 'T option) (used: 'T) =
    limit |> Option.forall (fun limit -> used <= limit)

/// What must hold after every command, whatever happened.
let private check (before: Drive) (after: Drive) =
    let state = after.State
    let budget = state.Budget
    Expect.isTrue (Spend.isValid budget.Reserved) "reserved is never negative"
    Expect.equal budget.Reserved (sum (state.Steps |> List.map _.Reserved)) "the run reserves what its steps reserve"
    Expect.equal budget.Spent (sum (state.Steps |> List.map _.Spent)) "the run spent what its steps spent"

    for step in state.Steps do
        if not (Run.isLive step) then
            Expect.equal step.Reserved Spend.zero "only live steps reserve"

    match after.Last with
    | Ok events when
        events
        |> List.exists (fun event ->
            match event with
            | Event.StepStarted _
            | Event.ChildCarved _ -> true
            | _ -> false)
        ->
        let used = Spend.add budget.Spent budget.Reserved
        Expect.isTrue (within budget.Limits.Usd used.Usd) "dollars reserved and spent stay within the limit"
        Expect.isTrue (within budget.Limits.Tokens used.Tokens) "tokens reserved and spent stay within the limit"
        Expect.isTrue (within budget.Limits.Steps used.Steps) "steps reserved and spent stay within the limit"
    | _ -> ()

    for earlier in before.State.Steps do
        match earlier.Status with
        | StepStatus.Ended(StepOutcome.Done output) ->
            Expect.equal (Run.output earlier.Id state) (Some output) "a done step stays done, with its output"
        | _ -> ()

let private run (limits: Budget) (acts: Act list) : Drive =
    acts
    |> List.fold
        (fun (drive: Drive) act ->
            match act with
            | Passing seconds -> drive |> wait (int64 (small seconds * 200))
            | _ ->
                match command drive act with
                | None -> drive
                | Some(by, command) ->
                    let sent =
                        {
                            Command = command
                            By = by
                            At = drive.Now + second
                        }

                    let restored = roundTrip Codecs.state drive.State
                    Expect.equal restored drive.State "the state survives its JSON"

                    Expect.equal
                        (Run.handle restored sent)
                        (Run.handle drive.State sent)
                        "a restored state decides alike"

                    Expect.equal (roundTrip Codecs.command command) command "the command survives its JSON"
                    let next = drive |> send by command

                    match next.Last with
                    | Ok _ -> Expect.equal next.State.Seq (int64 next.Events.Length) "the state counts the events"
                    | Error _ -> Expect.equal next.State drive.State "a rejection changes nothing"

                    check drive next
                    next)
        (created limits)

let private config =
    { FsCheckConfig.defaultConfig with
        maxTest = 300
        endSize = 80
    }

let private limitsOf (usd: int) (tokens: int) (steps: int) (wall: int) =
    budget
        (if usd % 3 = 0 then None else Some(dollars usd * 2m))
        (if tokens % 3 = 0 then
             None
         else
             Some(int64 (small tokens * 200)))
        (if steps % 3 = 0 then None else Some(small steps + 1))
        (if wall % 3 = 0 then
             None
         else
             Some(int64 (small wall * 900)))

[<Tests>]
let tests =
    testList
        "Run properties"
        [
            testPropertyWithConfig
                config
                "the state is the fold of the log, through its JSON; the budget's guarantees hold after every command"
                (fun (usd: int, tokens: int, steps: int, wall: int, acts: Act list) ->
                    let drive = run (limitsOf usd tokens steps wall) acts
                    let events = drive.Events

                    let read =
                        events
                        |> List.map (fun event ->
                            match Codec.decodeText Codecs.event (Codec.encodeText Codecs.event event) with
                            | Ok event -> event
                            | Error issues -> failtest (Issue.render issues))

                    Expect.equal read events "every event survives its JSON"
                    Expect.equal (Machine.replay machine read) drive.State "replaying the stored log gives the state"

                    for intent in drive.Intents do
                        Expect.equal (roundTrip Codecs.intent intent) intent "intents survive their JSON")

            testPropertyWithConfig
                config
                "children never get more than the parent had available, and what they spend is charged once"
                (fun (usd: int, steps: int, acts: Act list) ->
                    let drive = run (limitsOf usd 0 steps 0) acts

                    let reported =
                        drive.Events
                        |> List.choose (fun event ->
                            match event with
                            | Event.ChildReported(step, run, _, _) -> Some(step, run)
                            | _ -> None)

                    Expect.equal (List.distinct reported) reported "each child reports once")
        ]
