namespace Lem.Runs.Host

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Runs

/// How a run host runs its runs.
type RunSettings =
    {
        /// A run's snapshot is saved once this many events were appended after the last one.
        SnapshotEvery: int64
        /// A subscriber more than this many events behind gets the latest snapshot first.
        MaxGap: int64
    }

    override this.ToString() =
        "RunSettings(snapshot every "
        + string this.SnapshotEvery
        + ", max gap "
        + string this.MaxGap
        + ")"

module RunSettings =
    let defaults: RunSettings = { SnapshotEvery = 256L; MaxGap = 1024L }

/// The runs capability (spec §8.1): what strategies, agents and the protocol use to create runs, send
/// them commands, read them and wait for their end. `RunHost.capability` gives one over a host.
type Runs =
    {
        Send: string -> IdempotencyKey -> Attribution -> Command -> CancellationToken -> Task<Outcome>
        State: string -> CancellationToken -> Task<Snapshot<RunState>>
        AwaitEnd: string -> CancellationToken -> Task<RunEnd>
    }

    override _.ToString() = "Runs"

/// An environment with the runs capability.
type IRuns =
    abstract Runs: Runs

module Runs =
    /// Sends a command to a run (`Cancel` goes on the control path).
    let send<'R when 'R :> IRuns and 'R :> IScope>
        (run: string)
        (key: IdempotencyKey)
        (by: Attribution)
        (command: Command)
        : Eff<'R, Outcome> =
        fun env -> env.Runs.Send run key by command env.Scope.Cancellation

    /// Creates a run.
    let create<'R when 'R :> IRuns and 'R :> IScope> (key: IdempotencyKey) (by: Attribution) (spec: RunSpec) =
        send<'R> spec.Id key by (Command.Create spec)

    /// A run's state and the sequence number of its last event.
    let state<'R when 'R :> IRuns and 'R :> IScope> (run: string) : Eff<'R, Snapshot<RunState>> =
        fun env -> env.Runs.State run env.Scope.Cancellation

    /// Waits until a run ends, and returns how.
    let awaitEnd<'R when 'R :> IRuns and 'R :> IScope> (run: string) : Eff<'R, RunEnd> =
        fun env -> env.Runs.AwaitEnd run env.Scope.Cancellation

/// Runs runs (spec §8.1): one actor per run stream, the single writer of its log, started from the
/// latest snapshot. It interprets the run's intents: the run's program is driven (one at a time per
/// run), the wall timer sleeps on the clock, child runs are created, cancelled and report their end to
/// their parent's step. Use the functions of `RunHost`.
[<Sealed>]
type RunHost<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
    internal
    (
        env: 'R,
        log: EventLog<Event>,
        snapshots: SnapshotStore,
        programs: Map<string, RunProgram<'R>>,
        settings: RunSettings
    ) =
    // The sequence number of each run's latest snapshot that this host knows of.
    let saved = ConcurrentDictionary<StreamId, int64>()
    // The runs whose program is being driven, with how often it was asked to drive again meanwhile.
    let driving = ConcurrentDictionary<string, int>()

    let mutable registry: ActorRegistry<RunCommand, Event, RunState> option = None

    let actors () =
        match registry with
        | Some registry -> registry
        | None -> invalidOp "The run host is not ready."

    /// The sender of the commands of interpreters.
    let interpreter = Attribution.system "interpreter"
    /// The sender of the commands a run's program sends.
    let programBy = Attribution.system "run"
    /// The sender of commands between runs (children created, cancelled, reporting).
    let runsBy = Attribution.system "runs"

    let stamp (by: Attribution) (command: Command) : Eff<'R, RunCommand> =
        Clock.now
        |> Eff.map (fun now ->
            {
                Command = command
                By = by
                At = now.UnixMicroseconds
            })

    let result (command: Command) : Eff<'R, RunCommand list> =
        stamp interpreter command |> Eff.map List.singleton

    /// Saves the actor's snapshot if enough events were appended since the last one.
    let checkpoint (actor: Actor<RunCommand, Event, RunState>) : Eff<'R, unit> =
        eff {
            let current = Actor.snapshot actor
            let last = saved.GetOrAdd(actor.Stream, 0L)

            if current.Seq - last >= settings.SnapshotEvery then
                do! Snapshots.save snapshots RunLog.snapshot actor.Stream current
                saved[actor.Stream] <- current.Seq
        }

    let sendTo
        (urgent: bool)
        (stream: StreamId)
        (key: IdempotencyKey)
        (by: Attribution)
        (command: Command)
        : Eff<'R, Outcome> =
        eff {
            let! sent = stamp by command

            let envelope =
                {
                    Command = sent
                    Key = key
                    By = by
                    Cause = None
                }

            match! ActorRegistry.get (actors ()) stream with
            | None -> return Stopped
            | Some actor ->
                let! outcome =
                    if urgent then
                        Actor.interrupt actor envelope
                    else
                        Actor.send actor envelope

                do! checkpoint actor
                return outcome
        }

    let current (run: string) : Eff<'R, Snapshot<RunState>> =
        eff {
            match! ActorRegistry.get (actors ()) (Run.stream run) with
            | Some actor -> return Actor.snapshot actor
            | None -> return invalidOp "The run host is stopped."
        }

    let suspend (reason: string) : Eff<'R, 'T> = fun _ -> raise (RunSuspended reason)

    /// A rejection of a program's command: the run cannot go on now, or the program has a defect.
    let refuse (rejection: Rejection) : Eff<'R, 'T> =
        if RunProgram.suspends rejection then
            suspend rejection.Message
        else
            fun _ -> invalidOp ("The run refused a program's command: " + string rejection)

    let resultOf (outcome: StepOutcome) : Result<Json, string> =
        match outcome with
        | StepOutcome.Done output -> Ok output
        | StepOutcome.Failed reason -> Error reason
        | StepOutcome.Skipped reason -> Error("skipped: " + reason)

    /// Waits for a live step's end, after the event that started it.
    let awaitStep (stream: StreamId) (after: int64) (id: string) : Eff<'R, Result<Json, string>> =
        RunLog.awaitEvent log stream after (fun event ->
            match event with
            | Event.StepEnded(step, outcome, _) when step = id -> Some(resultOf outcome)
            | Event.StepCancelled step when step = id -> Some(Error "cancelled")
            | Event.StepInDoubt step when step = id -> Some(Error "in doubt")
            | _ -> None)

    /// Waits for a step's child run to report its end.
    let awaitChild (stream: StreamId) (after: int64) (id: string) : Eff<'R, RunEnd> =
        RunLog.awaitEvent log stream after (fun event ->
            match event with
            | Event.ChildReported(step, _, ended, _) when step = id -> Some ended
            | _ -> None)

    /// The run's side of a drive, for its program.
    let context (state: RunState) (recovering: string list) : RunContext<'R> =
        let stream = Run.stream state.Id

        let send (what: string) (command: Command) =
            sendTo false stream (IdempotencyKey(string stream + "/" + what)) programBy command

        let attemptOf (existing: Step option) =
            (existing |> Option.map _.Attempt |> Option.defaultValue 0) + 1

        let started (id: string) (attempt: int) (before: int64) (outcome: Outcome) : Eff<'R, Step> =
            eff {
                match outcome with
                | Rejected rejection -> return! refuse rejection
                | Stopped -> return! suspend "The run's actor stopped."
                | Accepted _ ->
                    let! after = current state.Id

                    match Run.tryStep id after.State with
                    // Started by this send: a child run can even have ended by now.
                    | Some step when step.Attempt = attempt && step.Seq > before -> return step
                    | _ -> return! suspend ("The run's budget cannot cover step " + id + ".")
            }

        {
            Run = state
            Recovering = recovering
            Step =
                fun start work ->
                    eff {
                        let! now = current state.Id
                        let existing = Run.tryStep start.Id now.State

                        match existing |> Option.bind RunProgram.recorded with
                        | Some answer -> return answer
                        | None ->
                            match existing with
                            | Some step when Run.isLive step -> return! awaitStep stream step.Seq start.Id
                            | _ ->
                                let attempt = attemptOf existing
                                let prefix = "step/" + start.Id + "/" + string attempt
                                // Keyed by the head too: a start the budget refused is asked again after a raise.
                                let! outcome = send (prefix + "/start@" + string now.Seq) (Command.StartStep start)
                                let! _ = started start.Id attempt now.Seq outcome
                                let charges = ref 0

                                let handle: StepHandle<'R> =
                                    {
                                        Step = start.Id
                                        Attempt = attempt
                                        Charge =
                                            fun spend ->
                                                eff {
                                                    charges.Value <- charges.Value + 1

                                                    match!
                                                        send
                                                            (prefix + "/charge/" + string charges.Value)
                                                            (Command.Charge(start.Id, spend))
                                                    with
                                                    | Rejected rejection -> return! refuse rejection
                                                    | _ -> return ()
                                                }
                                    }

                                let! answer = work handle

                                let ended =
                                    match answer with
                                    | Ok output -> StepOutcome.Done output
                                    | Error reason -> StepOutcome.Failed reason

                                match! send (prefix + "/end") (Command.EndStep(start.Id, ended)) with
                                | Rejected rejection when rejection.Code = Rejections.StepNotRunning ->
                                    return! suspend ("Step " + start.Id + " was cancelled.")
                                | Rejected rejection -> return! refuse rejection
                                | _ -> return answer
                    }
            Child =
                fun start child ->
                    eff {
                        let! now = current state.Id
                        let existing = Run.tryStep start.Id now.State

                        match existing |> Option.bind (fun step -> step.Child |> Option.bind _.End) with
                        | Some ended -> return ended
                        | None ->
                            match existing with
                            | Some step when step.Child.IsSome && Run.isLive step ->
                                return! awaitChild stream step.Seq start.Id
                            | _ ->
                                let attempt = attemptOf existing

                                let! outcome =
                                    send
                                        ("step/" + start.Id + "/" + string attempt + "/start@" + string now.Seq)
                                        (Command.StartChild(start, child))

                                let! step = started start.Id attempt now.Seq outcome
                                return! awaitChild stream (step.Seq - 1L) start.Id
                    }
            Send = send
        }

    /// Runs the program of a run once, and ends the run as the program says.
    let runProgram (state: RunState) (recovering: string list) : Eff<'R, unit> =
        eff {
            match programs.TryFind state.Kind, state.Status with
            | Some program, RunStatus.Active ->
                let stream = Run.stream state.Id
                let ending = IdempotencyKey(string stream + "/end/" + string state.Seq)
                let! cancellation = Eff.cancellation
                let! outcome = Eff.catch (program.Drive(context state recovering))

                match outcome with
                | Ok ended ->
                    match RunProgram.command ended with
                    | Some command ->
                        let! _ = sendTo false stream ending programBy command
                        return ()
                    | None -> return ()
                | Error(RunSuspended _) -> return ()
                | Error(:? OperationCanceledException as e) when cancellation.IsCancellationRequested ->
                    // Cancelled or stopped: the actor knows, and nothing is reported.
                    ExceptionDispatchInfo.Throw e
                    return ()
                | Error e ->
                    let! _ =
                        sendTo
                            false
                            stream
                            ending
                            programBy
                            (Command.Fail("the run's program failed: " + e.GetType().Name))

                    return ()
            // Runs of kinds with no program are driven from outside (a session, a client).
            | _ -> return ()
        }

    /// Claims the drive of a run, or asks the one in progress to drive again once it ends.
    let claim (run: string) : bool =
        let mutable claimed = None

        while claimed.IsNone do
            if driving.TryAdd(run, 0) then
                claimed <- Some true
            else
                match driving.TryGetValue run with
                | true, waiting when driving.TryUpdate(run, waiting + 1, waiting) -> claimed <- Some false
                | _ -> ()

        claimed.Value

    let drive (request: RunDrive) : Eff<'R, RunCommand list> =
        eff {
            if claim request.Run then
                let stream = Run.stream request.Run
                let mutable recovering = request.Recovering
                let mutable held = true

                try
                    while held do
                        if not recovering.IsEmpty then
                            let! before = current request.Run

                            let! _ =
                                sendTo
                                    false
                                    stream
                                    (IdempotencyKey(string stream + "#" + string before.Seq + "/recover"))
                                    interpreter
                                    Command.Recover

                            ()

                        let! now = current request.Run
                        do! runProgram now.State recovering
                        recovering <- []

                        if driving.TryRemove(KeyValuePair(request.Run, 0)) then
                            held <- false
                        else
                            driving[request.Run] <- 0
                finally
                    if held then
                        driving.TryRemove request.Run |> ignore

            return []
        }

    let armWall (at: int64) : Eff<'R, RunCommand list> =
        eff {
            let! started = Clock.now
            let mutable now = started.UnixMicroseconds

            // The wall clock decides: a delay runs on the monotonic clock, which may drift from it.
            while now < at do
                do! Clock.sleep (TimeSpan.FromTicks((at - now) * 10L))
                let! later = Clock.now
                now <- later.UnixMicroseconds

            return
                [
                    {
                        Command = Command.ExpireWall
                        By = interpreter
                        At = now
                    }
                ]
        }

    let createChild (spec: RunSpec) : Eff<'R, RunCommand list> =
        eff {
            match spec.Parent with
            | None -> return []
            | Some parent ->
                let key = IdempotencyKey(string (Run.stream parent.Run) + "/child/" + spec.Id)

                match! sendTo false (Run.stream spec.Id) key runsBy (Command.Create spec) with
                | Rejected rejection when rejection.Code <> Rejections.Created ->
                    return!
                        result (Command.ChildEnded(parent.Step, spec.Id, RunEnd.Failed rejection.Message, Spend.zero))
                // Created, or created already (recovery asks again), or its actor stopped: the next
                // start of this run asks again with the same key.
                | _ -> return []
        }

    let interpret (stream: StreamId) (intent: Intent) : Eff<'R, RunCommand list> =
        match intent with
        | Intent.Drive request -> drive request
        | Intent.ArmWall at -> armWall at
        | Intent.CreateChild spec -> createChild spec
        // A cancel goes on the control path (`RunHost.send`), which cancelled the work already.
        | Intent.CancelWork -> Eff.ret []
        | Intent.CancelChild(run, reason) ->
            sendTo
                true
                (Run.stream run)
                (IdempotencyKey(string stream + "/cancel/" + run))
                runsBy
                (Command.Cancel reason)
            |> Eff.map (fun _ -> [])
        | Intent.ReportEnd ended ->
            sendTo
                false
                (Run.stream ended.Parent.Run)
                (IdempotencyKey(string (Run.stream ended.Run) + "/report"))
                runsBy
                (Command.ChildEnded(ended.Parent.Step, ended.Run, ended.End, ended.Spent))
            |> Eff.map (fun _ -> [])

    let start (stream: StreamId) : Eff<'R, Actor<RunCommand, Event, RunState>> =
        eff {
            let spec =
                { ActorSpec.create stream Run.machine log (interpret stream) with
                    Recover = Run.recover
                }

            let! from = ActorSnapshots.latest snapshots RunLog.snapshot spec
            let! actor = Actor.startFrom from spec
            saved[stream] <- from.Seq
            do! checkpoint actor
            return actor
        }

    do registry <- Some((Eff.run env (ActorRegistry.createWith start)).GetAwaiter().GetResult())

    member _.Env = env
    member _.Log = log
    member _.Snapshots = snapshots
    member _.Settings = settings

    /// The actors of the runs this host runs.
    member _.Registry = actors ()

    member internal _.Send(urgent, stream, key, by, command) = sendTo urgent stream key by command

    override _.ToString() = "RunHost"

/// Runs as clients, sessions and the protocol use them (spec §8.1, §17: `run/*`). Every command carries an
/// idempotency key and the attribution of its sender; commands are handled one at a time by the run's
/// actor, in arrival order.
module RunHost =
    /// A host for the runs in a log (typed with `RunLog.typed`), with their snapshots, driving each run
    /// with the program of its kind (runs of other kinds are driven from outside). Actors outlive the
    /// scopes of the calls that start them: stop the host.
    let create<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (log: EventLog<Event>)
        (snapshots: SnapshotStore)
        (programs: RunProgram<'R> list)
        (settings: RunSettings)
        : Eff<'R, RunHost<'R>> =
        let programs =
            programs |> List.map (fun program -> program.Kind, program) |> Map.ofList

        fun env -> Task.FromResult(RunHost(env, log, snapshots, programs, settings))

    /// Sends a command to a run. `Cancel` goes on the control path (`Actor.interrupt`): it cancels the
    /// run's work at once and goes before queued commands.
    let send<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (host: RunHost<'R>)
        (run: string)
        (key: IdempotencyKey)
        (by: Attribution)
        (command: Command)
        : Eff<'R, Outcome> =
        let urgent =
            match command with
            | Command.Cancel _ -> true
            | _ -> false

        host.Send(urgent, Run.stream run, key, by, command)

    /// Creates a run; its program (by kind) starts at once.
    let createRun<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (host: RunHost<'R>)
        (key: IdempotencyKey)
        (by: Attribution)
        (spec: RunSpec)
        : Eff<'R, Outcome> =
        send host spec.Id key by (Command.Create spec)

    /// A run's state and the sequence number of its last event (starting its actor if needed).
    let state<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (host: RunHost<'R>)
        (run: string)
        : Eff<'R, Snapshot<RunState>> =
        eff {
            match! ActorRegistry.get host.Registry (Run.stream run) with
            | Some actor -> return Actor.snapshot actor
            | None -> return invalidOp "The run host is stopped."
        }

    /// Waits until a run ends, and returns how.
    let awaitEnd<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (host: RunHost<'R>)
        (run: string)
        : Eff<'R, RunEnd> =
        RunLog.awaitEnd host.Log run

    /// Follows a run's log: replays the events after a sequence number, then goes live; a subscriber
    /// more than `MaxGap` events behind gets the state from the latest snapshot first.
    let subscribe<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (host: RunHost<'R>)
        (run: string)
        (after: int64)
        (handle: Feed<RunState, Event> -> Eff<'R, bool>)
        : Eff<'R, int64> =
        Projection.subscribe
            host.Log
            host.Snapshots
            RunLog.projection
            host.Settings.MaxGap
            (Run.stream run)
            after
            handle

    /// The runs capability over this host, running its effects in the host's environment with the
    /// caller's cancellation.
    let capability<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>> (host: RunHost<'R>) : Runs =
        let within (cancellation: CancellationToken) (effect: Eff<'R, 'T>) : Task<'T> =
            Eff.run (host.Env.WithScope(Scope.ofCancellation cancellation)) effect

        {
            Send = fun run key by command cancellation -> within cancellation (send host run key by command)
            State = fun run cancellation -> within cancellation (state host run)
            AwaitEnd = fun run cancellation -> within cancellation (awaitEnd host run)
        }

    /// Stops every run's actor: commands in progress finish, programs are cancelled. A new host picks
    /// up from the log (the steps that were running are in doubt, and programs are driven again).
    let stop<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>> (host: RunHost<'R>) : Eff<'R, unit> =
        ActorRegistry.stop host.Registry
