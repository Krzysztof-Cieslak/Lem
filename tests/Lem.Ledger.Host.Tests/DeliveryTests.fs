/// Delivery (T301d): a session's `ledger.decision` request opens with the decision, is answered once when a
/// person settles it (also when the settlement's delivery was lost to a stopped host) and withdrawn when
/// it is discarded; a run step that waits on a decision resumes and ends once, across restarts.
module Lem.Ledger.Host.Tests.DeliveryTests

open System
open System.Threading
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Store.Fakes
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Sessions.Host.Fakes
open Lem.Runs.Host
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

let private owner = Attribution.create "user:alice" "tui"

let private sessionSettings: SessionSettings =
    { SessionSettings.defaults with
        Kinds = Delivery.register RequestKinds.builtIn
    }

/// A host's sessions, runs and ledger on one log: the ledger delivers to the sessions, except the intents
/// `drops` says a stopped host lost.
type private World =
    {
        Fakes: Fakes
        Log: InMemoryEventLog<Payload>
        Snapshots: InMemorySnapshots
        Runner: ScriptedTurnRunner<Env>
        Sessions: SessionHost<Env>
        Runs: RunHost<Env>
        Store: WorkingStore
        Ledger: LedgerService<Env>
    }

    member this.Env = this.Fakes.Env
    member this.Run(effect: Eff<Env, 'T>) : 'T = runIn this.Env effect

    override _.ToString() = "World"

let private startLedger
    (fakes: Fakes)
    (log: InMemoryEventLog<Payload>)
    (sessions: SessionHost<Env>)
    (drops: LedgerIntent -> bool)
    =
    let store = runIn fakes.Env (WorkingStore.start storeId log.Log)
    let delivering = Delivery.settings store (fun () -> Some sessions)

    let settings =
        { delivering with
            Deliver =
                fun intent ->
                    if drops intent then
                        Eff.ret ()
                    else
                        delivering.Deliver intent
        }

    store, runIn fakes.Env (LedgerService.start settings)

let private startOn
    (fakes: Fakes)
    (log: InMemoryEventLog<Payload>)
    (snapshots: InMemorySnapshots)
    (runner: ScriptedTurnRunner<Env>)
    (drops: LedgerIntent -> bool)
    : World =
    let sessions =
        runIn fakes.Env (SessionHost.create (SessionLog.typed log.Log) snapshots.Store runner.Runner sessionSettings)

    let runs =
        runIn fakes.Env (RunHost.create (RunLog.typed log.Log) snapshots.Store [] RunSettings.defaults)

    let store, ledger = startLedger fakes log sessions drops

    {
        Fakes = fakes
        Log = log
        Snapshots = snapshots
        Runner = runner
        Sessions = sessions
        Runs = runs
        Store = store
        Ledger = ledger
    }

let private deliversAll (_: LedgerIntent) = false

/// A stopped host lost the settlement's delivery: the decision is settled, its session not told.
let private losesSettlements (intent: LedgerIntent) =
    match intent with
    | LedgerIntent.Deliver _ -> true
    | _ -> false

let private world (turns: (int * TurnStep list) list) (drops: LedgerIntent -> bool) : World =
    startOn (fakes ()) (InMemoryEventLog<Payload>()) (InMemorySnapshots()) (ScriptedTurnRunner.byTurn turns) drops

/// The sessions the hosts here know (their session index): only `s1`.
let private known (session: string) = session = "s1"

/// The host stops and starts again on the same log: its ledger delivers what it missed at the start.
let private restart (w: World) : World =
    w.Run(LedgerService.stop w.Ledger)
    w.Run(SessionHost.stop w.Sessions)
    w.Run(RunHost.stop w.Runs)
    let next = startOn w.Fakes w.Log w.Snapshots w.Runner deliversAll
    next.Run(Delivery.recover next.Ledger next.Sessions known)
    next

/// Only the ledger stops and starts again (it lost what it was delivering); the sessions run on.
let private restartLedger (w: World) : World =
    w.Run(LedgerService.stop w.Ledger)
    let store, ledger = startLedger w.Fakes w.Log w.Sessions deliversAll

    let next =
        { w with
            Store = store
            Ledger = ledger
        }

    next.Run(Delivery.recover next.Ledger next.Sessions known)
    next

/// The host dies: nothing is stopped; a new host starts on what its log held at that moment (a copy:
/// the dead host's waiters and actors are gone with it), and delivers what it missed.
let private crash (w: World) : World =
    let next = startOn w.Fakes (copyOf w.Log) (InMemorySnapshots()) w.Runner deliversAll

    next.Run(Delivery.recover next.Ledger next.Sessions known)
    next

/// With no host running, the CLI's own ledger (`lem ledger reopen|settle`) on the same log: it
/// delivers nothing (`LedgerSettings.create`).
let private offline (w: World) (commands: LedgerService<Env> -> unit) =
    let store = runIn w.Fakes.Env (WorkingStore.start storeId w.Log.Log)
    let ledger = runIn w.Fakes.Env (LedgerService.start (LedgerSettings.create store))
    commands ledger
    runIn w.Fakes.Env (LedgerService.stop ledger)

/// The host stops (in order), and starts again only after `between`.
let private stopped (w: World) (between: unit -> unit) : World =
    w.Run(LedgerService.stop w.Ledger)
    w.Run(SessionHost.stop w.Sessions)
    w.Run(RunHost.stop w.Runs)
    between ()
    let next = startOn w.Fakes w.Log w.Snapshots w.Runner deliversAll
    next.Run(Delivery.recover next.Ledger next.Sessions known)
    next

/// Waits (up to 10 s) until a condition holds: intents run after their command's reply.
let private eventually (what: string) (condition: unit -> bool) =
    let deadline = DateTime.UtcNow.AddSeconds 10.0

    while not (condition ()) && DateTime.UtcNow < deadline do
        Thread.Sleep 5

    if not (condition ()) then
        failtest ("never: " + what)

let private session = "s1"

let private startSession (w: World) =
    match
        w.Run(SessionHost.start w.Sessions session (IdempotencyKey "s1/start") owner "sha256:base" (Some session))
    with
    | Accepted _ -> ()
    | other -> failtest (string other)

let private prompt (w: World) (key: string) =
    match
        w.Run(SessionHost.send w.Sessions session (IdempotencyKey key) owner (Command.Prompt("go", PromptMode.Steer)))
    with
    | Accepted _ -> ()
    | other -> failtest (string other)

let private events (w: World) : Event list =
    w.Log.Events(Session.stream session)
    |> List.map (fun recorded -> (EventLog.decode SessionLog.schema recorded).Event)

let private stateOf (w: World) : SessionState =
    (w.Run(SessionHost.state w.Sessions session)).State

let private requestId = DecisionRequest.id (idOf request)

let private opened (w: World) =
    events w
    |> List.filter (fun e ->
        match e with
        | Event.RequestOpened pending -> pending.Request.Id = requestId
        | _ -> false)

let private resolutions (w: World) : RequestResolved list =
    events w
    |> List.choose (fun e ->
        match e with
        | Event.RequestResolved resolved when resolved.Request = requestId -> Some resolved
        | _ -> None)

/// The events that gave an input to a turn: `InputsDelivered` at a step, or `TurnStarted` with it.
let private deliveries (w: World) (input: int64) : Event list =
    events w
    |> List.filter (fun e ->
        match e with
        | Event.InputsDelivered(_, _, inputs)
        | Event.TurnStarted(_, inputs, _, _) -> List.contains input inputs
        | _ -> false)

let private settleA (w: World) =
    ok (w.Run(LedgerService.settle w.Ledger alice (idOf request) (Answer.Choose(Key "a")) None 0))
    |> ignore

/// What each resolution of the decision's requests says, in order: the settled answer, or how it ended.
let private answers (w: World) : string list =
    resolutions w
    |> List.map (fun resolved ->
        match resolved.Resolution with
        | Resolution.Answered json ->
            match DecisionRequest.answer.Decode json with
            | Ok settled -> string settled.Settlement.Answer
            | Error issues -> failtest (string issues)
        | other -> string other)

/// The trace events recorded so far: their messages, and their attributes as text.
let private traceEvents (w: World) : (string * (string * string) list) list =
    w.Fakes.Traces.Records
    |> List.choose (fun record ->
        match record with
        | EventRecorded(_, _, message, attrs, _) -> Some(message, attrs |> List.map (fun a -> a.Key, string a.Value))
        | _ -> None)

/// The inputs the decision's resolutions became.
let private inputs (w: World) : int64 list = resolutions w |> List.choose _.Input

let private idle (w: World) (turns: int) =
    eventually ("turn " + string turns + " ends") (fun () ->
        let s = stateOf w
        s.Turns = turns && s.Running.IsNone)

let private settleWith (person: Person) (answer: string) (ledger: LedgerService<Env>) =
    runIn ledger.Env (LedgerService.settle ledger person (idOf request) (Answer.Choose(Key answer)) None 0)
    |> ok
    |> ignore

let private theInput (w: World) : int64 =
    match resolutions w with
    | [ { Input = Some input } ] -> input
    | other -> failtest ("one resolution as input: " + string other)

[<Tests>]
let tests =
    testList
        "Delivery"
        [
            test
                "settle; the ledger stops before the answer reaches the session (its intent lost) and starts again, twice: the running turn gets one RequestResolved and one InputsDelivered" {
                let w =
                    world [ 1, [ TurnStep.Think(TimeSpan.FromSeconds 60.0); TurnStep.Boundary ] ] losesSettlements

                startSession w
                prompt w "p1"
                eventually "turn 1 runs" (fun () -> (stateOf w).Running.IsSome)

                // The decision opens from the session: its request opens there, answered by no client.
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                eventually "the request opens" (fun () -> not (opened w).IsEmpty)

                match (stateOf w).Requests |> List.filter (fun r -> r.Request.Id = requestId) with
                | [ pending ] ->
                    Expect.equal pending.Request.Kind DecisionRequest.KindId "the kind"
                    Expect.equal pending.Request.Reply Reply.AsInput "as input"
                    Expect.equal pending.Request.Lifetime Lifetime.Session "across turns"
                    Expect.isEmpty pending.Capabilities "no client capability answers it"

                    Expect.isEmpty
                        (Session.offers [ DecisionRequest.KindId ] (stateOf w))
                        "offered to no client, whatever it offers"
                | other -> failtest (string other)

                // A person settles; the host stops before the settlement reaches the session.
                settleA w
                Expect.isEmpty (resolutions w) "not delivered: the host stopped"

                // The ledger starts again: what it missed is delivered, once.
                let w = restartLedger w
                eventually "delivered" (fun () -> not (resolutions w).IsEmpty)

                // Again, and the decision's actor recovers (it delivers the settlement in force again).
                let w = restartLedger w
                w.Run(LedgerService.get w.Ledger (idOf request)) |> ok |> ignore
                let input = theInput w

                match resolutions w with
                | [ {
                        Resolution = Resolution.Answered answer
                    } ] ->
                    match RequestKind.response Delivery.kind (Resolution.Answered answer) with
                    | Ok(Some settled) ->
                        Expect.equal settled.Decision (idOf request) "the decision"
                        Expect.equal settled.Settlement.Answer (Answer.Choose(Key "a")) "the answer"
                        Expect.equal settled.Settlement.By alice.User "by the person"
                    | other -> failtest (string other)
                | other -> failtest (string other)

                // The turn reaches its boundary: the answer is delivered to it, once.
                w.Fakes.Clock.Advance(TimeSpan.FromSeconds 60.0)
                eventually "the turn takes it" (fun () -> not (deliveries w input).IsEmpty)
                eventually "the turn ends" (fun () -> (stateOf w).Running.IsNone)

                Expect.equal (resolutions w).Length 1 "one RequestResolved"

                match deliveries w input with
                | [ Event.InputsDelivered(1, 1, _) ] -> ()
                | other -> failtest ("one InputsDelivered: " + string other)

                Expect.equal (opened w).Length 1 "asked once"
            }

            test "a settle while the session is idle starts the next turn with it, once over restarts" {
                let w = world [] losesSettlements
                startSession w
                prompt w "p1"
                eventually "turn 1 ends" (fun () -> (stateOf w).Turns = 1 && (stateOf w).Running.IsNone)

                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                eventually "the request opens" (fun () -> not (opened w).IsEmpty)
                settleA w

                // The whole host stops and starts again, twice.
                let w = restart w
                eventually "delivered" (fun () -> not (resolutions w).IsEmpty)
                let input = theInput w
                eventually "turn 2 ends" (fun () -> (stateOf w).Turns = 2 && (stateOf w).Running.IsNone)
                let w = restart w
                w.Run(LedgerService.get w.Ledger (idOf request)) |> ok |> ignore

                match deliveries w input with
                | [ Event.TurnStarted(2, _, _, _) ] -> ()
                | other -> failtest ("turn 2 starts with it: " + string other)

                Expect.equal (resolutions w).Length 1 "one RequestResolved"
                Expect.equal (stateOf w).Turns 2 "no other turn"

                Expect.isTrue
                    (w.Runner.Transcript
                     |> List.exists (fun line -> line.StartsWith "turn 2 started with" && line.Contains requestId))
                    "the turn saw the answer"
            }

            test "a discard cancels the request; the session hears it once" {
                let w = world [] deliversAll
                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                eventually "the request opens" (fun () -> not (opened w).IsEmpty)
                w.Run(LedgerService.discard w.Ledger alice (idOf request)) |> ok |> ignore
                eventually "withdrawn" (fun () -> not (resolutions w).IsEmpty)
                let w = restart w

                match resolutions w with
                | [ {
                        Resolution = Resolution.Cancelled reason
                    } ] -> Expect.equal reason "the decision was discarded" "the reason"
                | other -> failtest (string other)

                Expect.isEmpty
                    ((stateOf w).Requests |> List.filter (fun r -> r.Request.Id = requestId))
                    "no longer open"
            }

            test "a decision opened while the host stopped before asking is asked at the start" {
                let asks (intent: LedgerIntent) =
                    match intent with
                    | LedgerIntent.Ask _ -> true
                    | _ -> false

                let w = world [] asks
                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                Expect.isEmpty (opened w) "not asked: the host stopped"
                let w = restart w
                let w = restart w
                Expect.equal (opened w).Length 1 "asked once"
            }

            test
                "an ask whose request did not open (askOpen: the session stopped; the Ask intent lost) is opened once at the start, and its settlement starts one turn (T301j)" {
                let asks (intent: LedgerIntent) =
                    match intent with
                    | LedgerIntent.Ask _ -> true
                    | _ -> false

                // Turn 1 ends waiting for the decision, as CodeAct ends a turn on `LedgerError.AskPending`.
                let w = world [ 1, [ TurnStep.Finish(TurnResult.NeedInput [ requestId ]) ] ] asks

                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                prompt w "p1"
                idle w 1
                Expect.isEmpty (stateOf w).Requests "nothing open: the session keeps only open requests"

                // The hands' askOpen meets a stopped session host.
                w.Run(SessionHost.stop w.Sessions)

                match w.Run(Delivery.askOpen w.Sessions w.Store session (idOf request)) with
                | Error _ -> ()
                | Ok() -> failtest "opened through a stopped host"

                Expect.isEmpty (opened w) "not asked"

                // The next host's recovery asks, once, also when it starts again.
                w.Run(LedgerService.stop w.Ledger)
                w.Run(RunHost.stop w.Runs)
                let w = startOn w.Fakes w.Log w.Snapshots w.Runner deliversAll
                w.Run(Delivery.recover w.Ledger w.Sessions known)
                Expect.equal (opened w).Length 1 "asked at the start"
                let w = restart w
                Expect.equal (opened w).Length 1 "asked once"

                settleA w
                eventually "delivered" (fun () -> not (resolutions w).IsEmpty)
                let input = theInput w
                idle w 2
                let w = restart w
                w.Run(LedgerService.get w.Ledger (idOf request)) |> ok |> ignore

                match deliveries w input with
                | [ Event.TurnStarted(2, _, _, _) ] -> ()
                | other -> failtest ("turn 2 starts with it: " + string other)

                Expect.equal (resolutions w).Length 1 "one RequestResolved"
                Expect.equal (opened w).Length 1 "one request"
                Expect.equal (stateOf w).Turns 2 "one turn more"
            }

            test "reopen, then settle again: two requests and two distinct answers, each starting a turn the agent sees" {
                let w = world [] deliversAll
                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                eventually "the request opens" (fun () -> (opened w).Length = 1)
                settleA w
                idle w 1

                w.Run(LedgerService.reopen w.Ledger bob (idOf request) None) |> ok |> ignore
                eventually "asked again" (fun () -> (opened w).Length = 2)
                settleWith bob "b" w.Ledger
                eventually "delivered again" (fun () -> (resolutions w).Length = 2)
                idle w 2

                Expect.equal (answers w) [ "a"; "b" ] "two distinct answers, in order"

                match inputs w with
                | [ first; second ] ->
                    Expect.notEqual first second "two inputs"

                    match deliveries w first, deliveries w second with
                    | [ Event.TurnStarted(1, _, _, _) ], [ Event.TurnStarted(2, _, _, _) ] -> ()
                    | other -> failtest (string other)
                | other -> failtest (string other)

                for turn in [ 1; 2 ] do
                    Expect.isTrue
                        (w.Runner.Transcript
                         |> List.exists (fun line ->
                             line.StartsWith("turn " + string turn + " started with")
                             && line.Contains requestId))
                        ("turn " + string turn + " saw its answer")

                let w = restart w
                Expect.equal (answers w) [ "a"; "b" ] "nothing again after a restart"
                Expect.equal (opened w).Length 2 "asked twice"
            }

            test
                "a reopening and a settlement made with no host running (the CLI's ledger) reach the session at the next start" {
                let w = world [] deliversAll
                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                eventually "the request opens" (fun () -> (opened w).Length = 1)
                settleA w
                idle w 1

                let w =
                    stopped w (fun () ->
                        offline w (fun ledger ->
                            runIn ledger.Env (LedgerService.reopen ledger alice (idOf request) None)
                            |> ok
                            |> ignore

                            settleWith alice "b" ledger))

                eventually "the second settlement is delivered" (fun () -> (resolutions w).Length = 2)
                idle w 2
                Expect.equal (answers w) [ "a"; "b" ] "the new settlement"
                Expect.equal (opened w).Length 2 "asked again for the reopening"

                let w = restart w
                Expect.equal (answers w) [ "a"; "b" ] "once"
                Expect.equal (stateOf w).Turns 2 "no other turn"
            }

            test "settlements made with no host running are each delivered, in order, to their own request" {
                let w = world [] deliversAll
                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                eventually "the request opens" (fun () -> (opened w).Length = 1)

                let w =
                    stopped w (fun () ->
                        offline w (fun ledger ->
                            settleWith alice "a" ledger

                            runIn ledger.Env (LedgerService.reopen ledger alice (idOf request) None)
                            |> ok
                            |> ignore

                            settleWith alice "b" ledger))

                eventually "both delivered" (fun () -> (resolutions w).Length = 2)
                Expect.equal (answers w) [ "a"; "b" ] "each settlement, in order"
                Expect.equal (opened w).Length 2 "each to its own request"
                let w = restart w
                Expect.equal (answers w) [ "a"; "b" ] "once"
            }

            test "the host crashes right after the session accepted the answer: the next host delivers nothing twice" {
                let w = world [] deliversAll
                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                eventually "the request opens" (fun () -> (opened w).Length = 1)
                settleA w
                eventually "delivered" (fun () -> (resolutions w).Length = 1)

                // Nothing stops: the next host starts on the log as it was.
                let w = crash w
                // The decision's actor recovers too: it delivers the settlement in force again.
                w.Run(LedgerService.get w.Ledger (idOf request)) |> ok |> ignore
                let w = crash w
                w.Run(LedgerService.get w.Ledger (idOf request)) |> ok |> ignore

                Expect.equal (answers w) [ "a" ] "one RequestResolved"
                Expect.equal (opened w).Length 1 "asked once"

                match deliveries w (theInput w) with
                | [ Event.TurnStarted(1, _, _, _) ] -> ()
                | other -> failtest ("one turn takes it: " + string other)
            }

            test
                "the host crashes after the settlement was recorded, before the session was told: the next host tells it once" {
                let w = world [] losesSettlements
                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                eventually "the request opens" (fun () -> (opened w).Length = 1)
                settleA w
                Expect.isEmpty (resolutions w) "not told"

                let w = crash w
                eventually "delivered" (fun () -> (resolutions w).Length = 1)
                let w = crash w
                w.Run(LedgerService.get w.Ledger (idOf request)) |> ok |> ignore
                Expect.equal (answers w) [ "a" ] "one RequestResolved"
                Expect.equal (deliveries w (theInput w)).Length 1 "one turn takes it"
            }

            test "decisions from sessions the host does not know, or that are closed, are skipped at the start" {
                let nothing (_: LedgerIntent) = true
                let w = world [] nothing
                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore

                let ghost =
                    { request with
                        Key = Key "ghost"
                        Scope = Scope.Session "ghost"
                        Origin = Origin.Session("ghost", None)
                    }

                w.Run(LedgerService.openDecision w.Ledger agent ghost) |> ok |> ignore

                match w.Run(SessionHost.send w.Sessions session (IdempotencyKey "close") owner Command.Close) with
                | Accepted _ -> ()
                | other -> failtest (string other)

                let before = events w
                let w = restart w
                let w = restart w
                Expect.equal (events w) before "nothing sent to the closed session"
                Expect.isEmpty (w.Log.Events(Session.stream "ghost")) "nothing sent to the unknown one"

                // Skipped, not sent and refused: the trace says which, and why.
                let traced = traceEvents w

                Expect.isTrue
                    (traced
                     |> List.exists (fun (message, attrs) ->
                         message = "ledger.delivery-skipped" && List.contains ("session", "ghost") attrs))
                    "the unknown session is skipped"

                Expect.isTrue
                    (traced
                     |> List.exists (fun (message, attrs) ->
                         message = "ledger.delivery-skipped"
                         && List.contains ("session", session) attrs
                         && List.contains ("why", "closed") attrs))
                    "the closed one is skipped"

                Expect.isFalse
                    (traced |> List.exists (fun (message, _) -> message = "ledger.delivery-refused"))
                    "no session was sent a command it refused"
            }

            test "a generation never asked whose settlement reached an earlier request is not asked again" {
                let asks (intent: LedgerIntent) =
                    match intent with
                    | LedgerIntent.Ask _ -> true
                    | _ -> false

                let w = world [] asks
                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore

                // An earlier request with the decision's id (as an earlier generation's would be) is open;
                // this generation's ask never reached the session, and its settlement answers that request.
                let earlier =
                    RequestKind.request
                        Delivery.kind
                        requestId
                        "earlier"
                        RequestOrigin.Session
                        Reply.AsInput
                        Lifetime.Session
                        {
                            Decision = idOf request
                            Question = request.Question
                            Response = request.Response
                            Context = None
                            Options = []
                            Reason = None
                        }

                match
                    w.Run(
                        SessionHost.send
                            w.Sessions
                            session
                            (IdempotencyKey "earlier")
                            owner
                            (Command.OpenRequest earlier)
                    )
                with
                | Accepted _ -> ()
                | other -> failtest (string other)

                settleA w
                eventually "answered" (fun () -> (resolutions w).Length = 1)

                // Reopened with no host running: the next start asks for the reopening, and only for it.
                let w =
                    stopped w (fun () ->
                        offline w (fun ledger ->
                            runIn ledger.Env (LedgerService.reopen ledger alice (idOf request) None)
                            |> ok
                            |> ignore))

                let reopened = (ok (w.Run(LedgerService.get w.Ledger (idOf request)))).Seq

                let expected =
                    RequestOrigin.Stream(
                        EventRef.create (StreamId(Decision.streamName storeId (idOf request))) reopened
                    )

                match (stateOf w).Requests |> List.filter (fun r -> r.Request.Id = requestId) with
                | [ pending ] -> Expect.equal pending.Request.Origin expected "the reopening's request"
                | other -> failtest (string other)

                Expect.equal (opened w).Length 2 "the earlier request and the reopening's: no other"
            }

            test "a generation never asked and since discarded sends nothing: no request opened only to be cancelled" {
                let asks (intent: LedgerIntent) =
                    match intent with
                    | LedgerIntent.Ask _ -> true
                    | _ -> false

                let w = world [] asks
                startSession w
                w.Run(LedgerService.openDecision w.Ledger agent request) |> ok |> ignore
                w.Run(LedgerService.discard w.Ledger alice (idOf request)) |> ok |> ignore
                let w = restart w
                let w = restart w
                Expect.isEmpty (opened w) "not asked"
                Expect.isEmpty (resolutions w) "nothing cancelled"
                Expect.equal (stateOf w).Turns 0 "no turn"
            }


            test "a run step that waits on a decision resumes and ends once, across restarts" {
                let w = world [] deliversAll
                let run = "r1"
                let step = "pick"

                let send (w: World) (key: string) (command: Lem.Runs.Command) =
                    match w.Run(RunHost.send w.Runs run (IdempotencyKey key) owner command) with
                    | Accepted _ -> ()
                    | other -> failtest (string other)

                send
                    w
                    "r1/create"
                    (Lem.Runs.Command.Create
                        {
                            Id = run
                            Kind = "manual"
                            Title = run
                            Input = Json.Null
                            Budget = Lem.Runs.Budget.unlimited
                            Parent = None
                            Depth = 0
                            MaxDepth = Lem.Runs.Run.DefaultMaxDepth
                        })

                send
                    w
                    "r1/start"
                    (Lem.Runs.Command.StartStep
                        {
                            Id = step
                            Parent = None
                            Kind = "decide"
                            Label = "pick a retry policy"
                            Input = ""
                            Reserve = Lem.Runs.Spend.step
                        })

                send w "r1/wait" (Lem.Runs.Command.WaitStep(step, "a decision"))

                let asked =
                    { request with
                        Key = Key "run-retry"
                        Origin = Origin.RunStep(run, step)
                    }

                let decision = idOf asked
                w.Run(LedgerService.openDecision w.Ledger agent asked) |> ok |> ignore

                // The step waits; the host stops before anyone settles.
                use stopped = new CancellationTokenSource()

                let waiting =
                    Eff.run
                        { w.Env with
                            Scope = Scope.ofCancellation stopped.Token
                        }
                        (Delivery.resumeStep w.Runs w.Ledger run step decision)

                stopped.Cancel()

                try
                    wait waiting |> ignore
                with _ ->
                    ()

                let w = restart w

                // The host waits again; a person settles.
                let waiting = Eff.run w.Env (Delivery.resumeStep w.Runs w.Ledger run step decision)

                ok (w.Run(LedgerService.settle w.Ledger alice decision (Answer.Choose(Key "b")) None 0))
                |> ignore

                match wait waiting with
                | Ok(Lem.Runs.StepOutcome.Done output) ->
                    match DecisionRequest.answer.Decode output with
                    | Ok settled -> Expect.equal settled.Settlement.Answer (Answer.Choose(Key "b")) "the answer"
                    | Error issues -> failtest (string issues)
                | other -> failtest (string other)

                // Another start waits again: the decision ended, and the step's commands are keyed by it.
                let w = restart w

                match w.Run(Delivery.resumeStep w.Runs w.Ledger run step decision) with
                | Ok(Lem.Runs.StepOutcome.Done _) -> ()
                | other -> failtest (string other)

                let runEvents =
                    w.Log.Events(Lem.Runs.Run.stream run)
                    |> List.map (fun recorded -> (EventLog.decode RunLog.schema recorded).Event)

                let count (matches: Lem.Runs.Event -> bool) =
                    runEvents |> List.filter matches |> List.length

                Expect.equal
                    (count (fun e ->
                        match e with
                        | Lem.Runs.Event.StepResumed s -> s = step
                        | _ -> false))
                    1
                    "resumed once"

                Expect.equal
                    (count (fun e ->
                        match e with
                        | Lem.Runs.Event.StepEnded(s, _, _) -> s = step
                        | _ -> false))
                    1
                    "ended once"

                // A decision another step asked is refused.
                match w.Run(Delivery.resumeStep w.Runs w.Ledger run "other" decision) with
                | Error(LedgerError.Invalid _) -> ()
                | other -> failtest (string other)
            }
        ]
