namespace Lem.Host

open System
open System.Threading
open System.Threading.Tasks
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Identity.Host
open Lem.Grants
open Lem.Grants.Host
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Prompt
open Lem.CodeAct

/// What a headless run (`lem run -p`) asks for.
type RunRequest =
    {
        Prompt: string
        /// Prompts this session instead of starting a new one (sessions persist across runs).
        Session: string option
        Title: string option
    }

    override this.ToString() =
        match this.Session with
        | Some session -> $"run in {session}"
        | None -> "run"

/// How a headless run talks to the person who started it (the CLI: standard error and the terminal).
[<NoEquality; NoComparison>]
type RunIo =
    {
        /// Shows a line of activity.
        Show: string -> unit
        /// Asks the person to answer a grant request (spec §13: only people answer); `None` when nobody
        /// can (no terminal), which denies it once.
        Answer: GrantRequest -> Task<GrantAnswer option>
        /// Asks the person what happened to a call that was running when the host stopped (a turn
        /// recovered at the host's start waits for it: codeact.md "Crash recovery"); `None` when nobody
        /// can (no terminal), which ends the run and leaves the decision open.
        Decide: OutcomeUnknown -> Task<OutcomeAnswer option>
        /// Cancelled when the person asks to interrupt the turn (Ctrl+C).
        Interrupt: CancellationToken
    }

    override _.ToString() = "RunIo"

/// How a headless run ended.
type RunOutcome =
    {
        Session: string
        Turn: int
        Ending: TurnEnd
        /// The questions of a `NeedInput` ending.
        Questions: string list
    }

    override this.ToString() =
        $"{this.Session} turn {this.Turn}: {this.Ending}"

/// `lem run -p`: one prompt, run headless to the end of its turn in the host's workspace (embedded
/// mode, spec §19.5). The person is signed in in process; grant requests and decisions about calls in
/// doubt are put to them through `RunIo.Answer` and `RunIo.Decide`; Ctrl+C interrupts the turn on the
/// control path.
[<RequireQualifiedAccess>]
module Headless =
    /// The client name a headless run signs in as.
    [<Literal>]
    let Client = "cli"

    /// `{"session", "turn", "ending", "questions"}`: what `--json` prints.
    let outcomeCodec: Codec<RunOutcome> =
        Codec.record {
            let! session = Codec.field "session" (fun (o: RunOutcome) -> o.Session) Codec.string
            and! turn = Codec.field "turn" (fun (o: RunOutcome) -> o.Turn) Codec.int
            and! ending = Codec.field "ending" (fun (o: RunOutcome) -> o.Ending) Codecs.turnEnd

            and! questions =
                Codec.field "questions" (fun (o: RunOutcome) -> o.Questions) (Codec.list Codec.string)

            return
                {
                    Session = session
                    Turn = turn
                    Ending = ending
                    Questions = questions
                }
        }

    /// Puts each grant request of the run to the person, until cancelled: requests of its session (a
    /// turn's host calls, T127b) and requests of no session (the components the run installs), those
    /// pending when the run starts (left by a host that stopped while it asked, and asked again now
    /// with the same key) first. One the person cannot answer (no terminal) is withdrawn by the host,
    /// saying so and how to allow it beforehand: nobody answered it, so it is no person's answer, and
    /// the next run asks again.
    let private answering
        (host: Host)
        (by: Attribution)
        (io: RunIo)
        (owns: string -> bool)
        (cancellation: CancellationToken)
        : Task =
        let env = Host.within host cancellation

        let pending = GrantsService.pending host.Grants

        let ours (request: GrantRequest) =
            match request.Context.Session with
            | None -> true
            | Some asking -> owns asking

        let put (request: GrantRequest) : Eff<HostEnv, unit> =
            eff {
                match! Eff.ofTask (fun () -> io.Answer request) with
                | Some answer ->
                    match! GrantsService.answer host.Grants by request.Id answer with
                    | Ok _ -> ()
                    | Error(GrantError.NotPending _) -> ()
                    | Error e -> io.Show $"  ✗ the answer to {request.Summary} was refused: {e}"
                | None ->
                    io.Show(GrantPrompts.unasked request)

                    match! GrantsService.withdraw host.Grants request.Id GrantPrompts.Unanswered with
                    | Ok _ -> ()
                    | Error(GrantError.NotPending _) -> ()
                    | Error e -> io.Show $"  ✗ {request.Summary} could not be withdrawn: {e}"
            }

        let handle (notice: GrantNotice) : Eff<HostEnv, bool> =
            eff {
                match notice.Event with
                | GrantEvent.Requested request when ours request -> do! put request
                | _ -> ()

                return true
            }

        task {
            try
                do!
                    Eff.run
                        env
                        (eff {
                            for request in pending.Requests do
                                if ours request then
                                    do! put request

                            let! _ = GrantsService.subscribe host.Grants pending.Seq handle
                            ()
                        })
            with _ ->
                // Cancelled, or the host stopped (its stores closed): nothing more to answer.
                ()
        }

    /// Puts each decision about a call in doubt that the session's turn waits for (open at `from`, or
    /// opened later) to the person, until cancelled; `stuck` gets the question nobody can answer.
    let private deciding
        (host: Host)
        (session: string)
        (by: Attribution)
        (io: RunIo)
        (from: SessionState)
        (stuck: string -> unit)
        (cancellation: CancellationToken)
        : Task =
        let env = Host.within host cancellation
        let asked = Collections.Generic.HashSet<string>(StringComparer.Ordinal)

        let decide (request: RequestSpec) : Eff<HostEnv, unit> =
            eff {
                if request.Kind = Recovery.KindId && asked.Add request.Id then
                    match Codec.decode Recovery.payload request.Payload with
                    | Error _ -> ()
                    | Ok card ->
                        match! Eff.ofTask (fun () -> io.Decide card) with
                        | None -> stuck card.Question
                        | Some answer ->
                            let! token = Eff.cancellation

                            let! outcome =
                                Eff.ofTask (fun () ->
                                    HostSessions.send
                                        host
                                        session
                                        $"{session}/decide/{request.Id}"
                                        by
                                        (Command.Answer(request.Id, Codec.encode Recovery.answer answer))
                                        token)

                            match outcome with
                            | Rejected rejection -> io.Show $"  ✗ the decision was refused: {rejection}"
                            | Accepted _
                            | Stopped -> ()
            }

        task {
            try
                do!
                    Eff.run
                        env
                        (eff {
                            for pending in from.Requests do
                                do! decide pending.Request

                            let! _ =
                                SessionHost.subscribe host.Sessions session from.Seq (fun feed ->
                                    match feed with
                                    | Feed.Next recorded ->
                                        match recorded.Event with
                                        | Event.RequestOpened pending ->
                                            decide pending.Request |> Eff.map (fun () -> true)
                                        | _ -> Eff.ret true
                                    | Feed.Reset _ -> Eff.ret true)

                            ()
                        })
            with _ ->
                // Cancelled, or the host stopped: nothing more to decide.
                ()
        }

    /// Shows what the session's turns do, until cancelled.
    let private following (host: Host) (session: string) (io: RunIo) (cancellation: CancellationToken) : Task =
        let env = Host.within host cancellation

        let contexts = ContextLog.typed host.Stores.Log

        task {
            try
                let! from = Eff.run env (EventLog.head contexts (ContextLog.stream session))

                let! _ =
                    Eff.run
                        env
                        (EventLog.subscribe contexts (ContextLog.stream session) from (fun recorded ->
                            for line in Activity.ofContext recorded.Event do
                                io.Show line

                            Eff.ret true))

                ()
            with _ ->
                // Cancelled, or the host stopped: nothing more to show.
                ()
        }

    /// Waits for the first turn that ends after a sequence number of the session's log and leaves the
    /// session waiting for nothing: a turn that ends waiting for background jobs (T143) or runs (T304k)
    /// resumes when they end, and the run goes on with it (the jobs die with the host); `show` says what it waits for
    /// and how the jobs ended. An interrupt while it waits ends it.
    let private ended
        (host: Host)
        (session: string)
        (after: int64)
        (show: string -> unit)
        : Eff<HostEnv, (int * TurnEnd) option> =
        eff {
            let result = ref None
            let waiting = ref None

            let! _ =
                SessionHost.subscribe host.Sessions session after (fun feed ->
                    match feed with
                    | Feed.Next recorded ->
                        match recorded.Event with
                        | Event.TurnEnded(turn, (TurnEnd.Completed(TurnResult.Waiting _) as ending), _) ->
                            for line in Activity.ending [] ending do
                                show line

                            waiting.Value <- Some turn
                            Eff.ret true
                        | Event.TurnEnded(turn, ending, _) ->
                            result.Value <- Some(turn, ending)
                            Eff.ret false
                        | Event.JobNotified input
                        | Event.RunNoted input
                        | Event.RunEndNotified input ->
                            for line in Activity.ofInput input do
                                show line

                            Eff.ret true
                        | Event.Interrupted(None, _) when waiting.Value.IsSome ->
                            result.Value <- waiting.Value |> Option.map (fun turn -> turn, TurnEnd.Interrupted)
                            Eff.ret false
                        | _ -> Eff.ret true
                    | Feed.Reset _ -> Eff.ret true)

            return result.Value
        }

    /// Whether a new session's turns could call their model: one is configured for the main role, and
    /// its provider's credentials resolve (spec §11.3). Checked before the session's environment
    /// installs anything, so a run that cannot call its model fails at once, saying what the turn
    /// would have said, rather than after a download.
    let modelReady (host: Host) : Eff<HostEnv, Result<unit, string>> =
        eff {
            let variants = Lem.Variants.Variants.ofResolution host.Resolution

            match
                Setup.value (Lem.Variants.Slots.modelRole "main") variants
                |> Option.map Lem.Models.ModelRef.tryParse
            with
            | None -> return Error "no model is configured for the main role (model.role.main)"
            | Some(Error reason) -> return Error $"model.role.main is not a model: {reason}"
            | Some(Ok model) ->
                match Setup.providers host.Extensions |> List.tryFind (fun p -> p.Id = model.Provider) with
                // Model access says so at the call.
                | None -> return Ok()
                | Some provider ->
                    match! Lem.Auth.AuthService.resolve host.Auth provider with
                    | Ok _ -> return Ok()
                    | Error e ->
                        let failure = Lem.Models.ChatError.Unavailable(provider.Id + ": " + string e)
                        return Error $"the model call would fail: {failure}"
        }

    /// Runs one prompt to the end of its turn.
    let run
        (host: Host)
        (request: RunRequest)
        (io: RunIo)
        (cancellation: CancellationToken)
        : Task<Result<RunOutcome, string>> =
        task {
            match! HostSessions.signInLocal host Client cancellation with
            | Error e -> return Error e
            | Ok signedIn ->
                let by = ClientSession.attribution signedIn
                use watching = CancellationTokenSource.CreateLinkedTokenSource cancellation
                // The run's session, once known: its turns' requests are the run's to answer.
                let running = ref request.Session

                let answers =
                    answering host by io (fun asking -> running.Value = Some asking) watching.Token

                try
                    let! session =
                        match request.Session with
                        | Some id ->
                            match HostSessions.tryFind host id with
                            | Some entry -> Task.FromResult(Ok entry)
                            | None -> Task.FromResult(Error $"no session {id} on this host")
                        | None ->
                            task {
                                // Before the session's environment installs components (a download).
                                match! Eff.run (Host.within host cancellation) (modelReady host) with
                                | Error e -> return Error e
                                | Ok() ->
                                    let id = string (host.Options.Ids.NewId())
                                    io.Show $"session {id}"
                                    return! HostSessions.create host by id request.Title cancellation
                            }

                    match session with
                    | Error e -> return Error e
                    | Ok entry ->
                        let id = entry.Session
                        running.Value <- Some id

                        // The session's environment and its sandbox, once, and what a person must know
                        // about it: e.g. that the sandbox the host asked for cannot run (spec §9.1,
                        // §19.5). The sandbox is opt-in (T137): off by default, quietly.
                        let! environment =
                            (Lem.Environments.EnvsHost.envs host.Environments).Get entry.Environment cancellation

                        match environment with
                        | Some record ->
                            let sandbox =
                                match record.Sandbox with
                                | Some sandbox -> " · sandbox: " + Lem.Environments.Envs.sandboxLabel sandbox
                                | None -> ""

                            let variables =
                                match Lem.Environments.Envs.variables record with
                                | [] -> ""
                                | names -> " · vars: " + String.concat ", " names

                            io.Show $"env: {record.Spec.Name} ({record.Spec.Provider}){sandbox}{variables}"

                            for warning in Lem.Environments.Envs.warnings record do
                                io.Show $"warning: {warning}"
                        | None -> ()

                        // Auto approvals, once: what runs without asking, and with what rights (T134).
                        let! approvals = Eff.run (Host.within host cancellation) (HostApprovals.view host id)

                        match HostApprovals.notice approvals with
                        | Some line -> io.Show line
                        | None -> ()

                        let follow = following host id io watching.Token
                        let! before = HostSessions.state host id cancellation
                        let key = $"{id}/prompt/{before.Seq}"

                        match!
                            HostSessions.send
                                host
                                id
                                key
                                by
                                (Command.Prompt(request.Prompt, PromptMode.Steer))
                                cancellation
                        with
                        | Rejected rejection -> return Error $"the prompt was refused: {rejection}"
                        | Stopped -> return Error "the session host stopped"
                        | Accepted appended ->
                            // A decision nobody here can make ends the wait for the turn.
                            use waiting = CancellationTokenSource.CreateLinkedTokenSource cancellation
                            let undecided = ref None

                            let stuck (question: string) =
                                undecided.Value <- Some question
                                waiting.Cancel()

                            let decisions = deciding host id by io before stuck watching.Token

                            use _ =
                                io.Interrupt.Register(fun () ->
                                    HostSessions.send
                                        host
                                        id
                                        $"{id}/interrupt/{appended.First}"
                                        by
                                        Command.Interrupt
                                        CancellationToken.None
                                    |> ignore)

                            let env = Host.within host waiting.Token

                            let! ended = Eff.run env (Eff.catch (ended host id appended.After io.Show))
                            watching.Cancel()
                            do! follow
                            do! decisions

                            match ended with
                            | Error(:? OperationCanceledException) when undecided.Value.IsSome ->
                                return
                                    Error(
                                        $"the session's turn waits for a decision about a call that was running when the host stopped: {undecided.Value.Value} Decide it from a terminal."
                                    )
                            | Error(:? OperationCanceledException) when cancellation.IsCancellationRequested ->
                                return Error "cancelled before the turn ended"
                            | Error _
                            | Ok None -> return Error "the host stopped before the turn ended"
                            | Ok(Some(turn, ending)) ->
                                let! state = HostSessions.state host id cancellation

                                let questions =
                                    match ending with
                                    | TurnEnd.Completed(TurnResult.NeedInput ids) -> HostSessions.questions state ids
                                    | _ -> []

                                return
                                    Ok
                                        {
                                            Session = id
                                            Turn = turn
                                            Ending = ending
                                            Questions = questions
                                        }
                finally
                    watching.Cancel()
                    answers.Wait(TimeSpan.FromSeconds 10.0) |> ignore
        }

    /// The exit code of a run: 0 done or waiting, 3 needs input, 130 interrupted, 1 otherwise.
    let exitCode (outcome: RunOutcome) : int =
        match outcome.Ending with
        | TurnEnd.Completed(TurnResult.Done _)
        | TurnEnd.Completed(TurnResult.Waiting _) -> 0
        | TurnEnd.Completed(TurnResult.NeedInput _) -> 3
        | TurnEnd.Interrupted -> 130
        | TurnEnd.Failed _
        | TurnEnd.Abandoned _ -> 1

    /// How a headless goal ended: its run and the run's status (ended, stuck, blocked or budget-limited).
    type GoalOutcome =
        {
            Run: string
            Status: Lem.Runs.RunStatus
        }

    /// The exit code of a goal: 0 complete, 3 stuck, blocked or out of budget (a person decides), 130
    /// interrupted, 1 otherwise.
    let goalExitCode (outcome: GoalOutcome) : int =
        match outcome.Status with
        | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> 0
        | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Cancelled _) -> 130
        | Lem.Runs.RunStatus.Ended _ -> 1
        | _ -> 3

    let private settled (status: Lem.Runs.RunStatus) =
        match status with
        | Lem.Runs.RunStatus.Ended _
        | Lem.Runs.RunStatus.Stuck _
        | Lem.Runs.RunStatus.Blocked _
        | Lem.Runs.RunStatus.BudgetLimited _ -> true
        | _ -> false

    /// Follows a run until it ends or stops for a person (stuck, blocked, out of budget): each step's end
    /// is a line of activity, and the grant requests of its agents' sessions are put to the person;
    /// Ctrl+C cancels it.
    let private follow
        (host: Host)
        (by: Attribution)
        (io: RunIo)
        (run: string)
        (cancellation: CancellationToken)
        : Task<Result<GoalOutcome, string>> =
        task {
            let env = Host.within host cancellation
            use watching = CancellationTokenSource.CreateLinkedTokenSource cancellation
            // Its agents' sessions (`agent-<run>-…`, `agent-goal-<run>-…`) name the run.

            let answers =
                answering host by io (fun asking -> asking.Contains(run, StringComparison.Ordinal)) watching.Token

            // Ctrl+C cancels the run; its end then ends the subscription.
            use _ =
                io.Interrupt.Register(fun () ->
                    Eff.run
                        env
                        (Lem.Runs.Host.RunHost.send
                            host.Runs
                            run
                            (IdempotencyKey($"{run}/cancel"))
                            by
                            (Lem.Runs.Command.Cancel "interrupted"))
                    |> ignore)

            try
                let shown = Collections.Generic.HashSet<string>()
                let mutable outcome = None

                // Each event of the run (its log replayed, then live): the steps that ended since, until
                // it settles.
                let mutable state = Lem.Runs.Run.initial

                let handle (item: Lem.Store.Feed<Lem.Runs.RunState, Lem.Runs.Event>) : Eff<HostEnv, bool> =
                    eff {
                        // The feed carries the state: folding it never asks the run's actor from inside its
                        // own subscription.
                        state <-
                            match item with
                            | Lem.Store.Feed.Reset snapshot -> snapshot.State
                            | Lem.Store.Feed.Next recorded -> Lem.Runs.Run.evolve state recorded.Event

                        for step: Lem.Runs.Step in state.Steps do
                            match step.Status with
                            | Lem.Runs.StepStatus.Ended ended when shown.Add(step.Id + "#" + string step.Attempt) ->
                                match step.Kind, ended with
                                | "verdict", _ -> ()
                                | "skip", _ -> io.Show $"  - {step.Label}: skipped"
                                | _, Lem.Runs.StepOutcome.Done _ -> io.Show $"  ✓ {step.Label}"
                                | _, Lem.Runs.StepOutcome.Failed reason -> io.Show $"  ✗ {step.Label}: {reason}"
                                | _, Lem.Runs.StepOutcome.Skipped reason -> io.Show $"  - {step.Label}: {reason}"
                            | _ -> ()

                        if settled state.Status then
                            outcome <- Some { Run = run; Status = state.Status }

                        return outcome.IsNone
                    }

                let! _ = Eff.run env (Lem.Runs.Host.RunHost.subscribe host.Runs run 0L handle)

                match outcome with
                | Some ended -> return Ok ended
                | None -> return Error $"the run {run} stopped being followed before it settled"
            finally
                watching.Cancel()
                answers.Wait(TimeSpan.FromSeconds 10.0) |> ignore
        }

    /// Starts a goal (`lem goal`), or resumes it when `resume` names its run, and follows it until it
    /// completes, fails, or stops for a person (stuck, blocked, out of budget): each step's end is a line
    /// of activity, and the grant requests of its workers' sessions are put to the person.
    let goal
        (host: Host)
        (spec: Lem.Goals.GoalSpec option)
        (resume: string option)
        (io: RunIo)
        (cancellation: CancellationToken)
        : Task<Result<GoalOutcome, string>> =
        task {
            match! HostSessions.signInLocal host Client cancellation with
            | Error e -> return Error e
            | Ok signedIn ->
                let by = ClientSession.attribution signedIn
                let env = Host.within host cancellation

                let! started =
                    match resume, spec with
                    | Some run, _ ->
                        task {
                            let key = IdempotencyKey($"goal/{run}/resume/{host.Options.Ids.NewId()}")

                            match!
                                Eff.run env (Lem.Runs.Host.RunHost.send host.Runs run key by Lem.Runs.Command.Resume)
                            with
                            | Accepted _ -> return Ok run
                            | Rejected rejection -> return Error(string rejection)
                            | Stopped -> return Error "the run host stopped"
                        }
                    | None, Some spec ->
                        task {
                            match! Eff.run env (modelReady host) with
                            | Error e -> return Error e
                            | Ok() ->
                                let id = "goal-" + string (host.Options.Ids.NewId())
                                let key = IdempotencyKey("goal/" + id)
                                return! Eff.run env (HostGoals.start (HostRuns.create host key) by id spec)
                        }
                    | None, None -> Task.FromResult(Error "nothing to start or resume")

                match started with
                | Error e -> return Error e
                | Ok run ->
                    io.Show $"goal {run}"
                    return! follow host by io run cancellation
        }

    /// Whether a workflow has agents anywhere (agent and goal nodes, resolvers, in bodies and sub
    /// workflows): only then does it need a model.
    let rec private needsModel (workflow: Json) : bool =
        let rec inNodes (nodes: Lem.Workflows.Node list) =
            nodes
            |> List.exists (fun node ->
                (node.Isolation |> Option.exists (fun i -> i.Resolver.IsSome))
                || match node.Kind with
                   | Lem.Workflows.NodeKind.Agent _
                   | Lem.Workflows.NodeKind.Goal _ -> true
                   | Lem.Workflows.NodeKind.Run _
                   | Lem.Workflows.NodeKind.Wait _
                   | Lem.Workflows.NodeKind.Script _
                   | Lem.Workflows.NodeKind.Ext _ -> false
                   | Lem.Workflows.NodeKind.FanOut f -> inNodes f.Body.Nodes
                   | Lem.Workflows.NodeKind.Loop l -> inNodes l.Body.Nodes
                   | Lem.Workflows.NodeKind.Sub(inner, _) -> needsModel inner)

        match Lem.Workflows.Ir.parse workflow with
        | Ok parsed -> inNodes parsed.Nodes
        // It fails its validation later, saying why.
        | Error _ -> false

    /// Starts a workflow (`lem workflow run`) and follows it until it ends or stops for a person.
    /// Runs a workflow headless: `requireModel` checks a model is set up first when the workflow has
    /// agents (workflow tests, whose agents are fakes, do not).
    let workflowWith
        (requireModel: bool)
        (host: Host)
        (workflow: Json)
        (inputs: Json)
        (io: RunIo)
        (cancellation: CancellationToken)
        : Task<Result<GoalOutcome, string>> =
        task {
            match! HostSessions.signInLocal host Client cancellation with
            | Error e -> return Error e
            | Ok signedIn ->
                let by = ClientSession.attribution signedIn
                let env = Host.within host cancellation

                let tools =
                    (HostWorkflows.tools host.Agents.Catalog host.Extensions
                     |> HostWorkflows.withWorker host.WorkflowWorker
                     |> HostWorkflows.withRequire host.RequireComponents)

                let! workflows =
                    Eff.run
                        env
                        (HostWorkflows.load
                            tools
                            host.Options.Paths.Data
                            host.Options.Workspace
                            host.Config.ProjectTrusted)

                // A workflow of commands only needs no model (one by name is looked up first).
                let needs =
                    requireModel
                    && (match HostWorkflows.resolve workflows workflow with
                        | Ok ir -> needsModel ir
                        | Error _ -> false)

                let! ready =
                    if needs then
                        Eff.run env (modelReady host)
                    else
                        Task.FromResult(Ok())

                match ready with
                | Error e -> return Error e
                | Ok() ->
                    let id = "workflow-" + string (host.Options.Ids.NewId())
                    let key = IdempotencyKey("workflow/" + id)

                    match!
                        Eff.run
                            env
                            (HostWorkflows.start
                                ((HostWorkflows.tools host.Agents.Catalog host.Extensions
                                  |> HostWorkflows.withWorker host.WorkflowWorker
                                  |> HostWorkflows.withRequire host.RequireComponents))
                                workflows
                                (HostRuns.create host key)
                                by
                                id
                                workflow
                                inputs)
                    with
                    | Error e -> return Error e
                    | Ok run ->
                        io.Show $"workflow {run}"
                        return! follow host by io run cancellation
        }

    /// Runs a workflow headless (a model set up first when it has agents).
    let workflow host workflow inputs io cancellation =
        workflowWith true host workflow inputs io cancellation
