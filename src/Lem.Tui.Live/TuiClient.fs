namespace Lem.Tui.Live

open System
open System.Threading
open System.Threading.Tasks
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Rpc
open Lem.Sessions
open Lem.Grants.Host
open Lem.Host
open Lem.Tui

/// The TUI's environment: its clock, its terminal and its scope.
type TuiEnv =
    {
        Clock: Clock
        Tty: Tty
        Scope: Scope
    }

    interface IClock with
        member env.Clock = env.Clock

    interface ITty with
        member env.Tty = env.Tty

    interface IScopeWith<TuiEnv> with
        member env.Scope = env.Scope
        member env.WithScope scope = { env with Scope = scope }

    override _.ToString() = "TuiEnv"

/// Which session the TUI shows.
[<RequireQualifiedAccess>]
type SessionChoice =
    /// A new one, with a title if given.
    | New of title: string option
    /// This one.
    | Resume of id: string
    /// The newest session of the workspace, or a new one if it has none.
    | Latest of workspace: string

    override this.ToString() =
        match this with
        | New _ -> "new"
        | Resume id -> "resume " + id
        | Latest workspace -> "latest in " + workspace

/// Which session the TUI follows now: notices of any other (one it left may still send a few) are
/// dropped before they reach the model.
[<Sealed>]
type Following() =
    let mutable session = ""

    member _.Session
        with get () = Volatile.Read &session
        and set (value: string) = Volatile.Write(&session, value)

    member this.Shows(id: string) = id = this.Session

    override this.ToString() = "following " + this.Session

/// Sessions the person asked to switch to, taken by the loop that follows them.
[<Sealed>]
type private Switches() =
    let gate = obj ()

    let mutable waiting =
        TaskCompletionSource<SessionChoice>(TaskCreationOptions.RunContinuationsAsynchronously)

    member _.Post(choice: SessionChoice) =
        lock gate (fun () -> waiting.TrySetResult choice |> ignore)

    /// The next switch asked for (after the last one taken).
    member _.Next: Task<SessionChoice> = lock gate (fun () -> waiting.Task)

    member _.Take() =
        lock gate (fun () ->
            if waiting.Task.IsCompleted then
                waiting <- TaskCompletionSource<SessionChoice>(TaskCreationOptions.RunContinuationsAsynchronously))

    override _.ToString() = "Switches"

/// The decisions the TUI follows (`ledger/subscribe`, T303a): one subscription per decision, cancelled
/// when the decisions panel leaves it (`$/cancelRequest` ends it at the host) or the TUI ends.
[<Sealed>]
type DecisionFeeds() =
    let gate = obj ()

    let running =
        Collections.Generic.Dictionary<Lem.Ledger.DecisionId, CancellationTokenSource>()

    /// A new subscription's cancellation (under the TUI's own), ending one already running for the decision.
    member _.Start(decision: Lem.Ledger.DecisionId, scope: CancellationToken) : CancellationToken =
        lock gate (fun () ->
            match running.TryGetValue decision with
            | true, earlier ->
                earlier.Cancel()
                earlier.Dispose()
            | _ -> ()

            let source = CancellationTokenSource.CreateLinkedTokenSource scope
            running[decision] <- source
            source.Token)

    /// Ends the decision's subscription, if one runs.
    member _.Stop(decision: Lem.Ledger.DecisionId) =
        lock gate (fun () ->
            match running.TryGetValue decision with
            | true, source ->
                running.Remove decision |> ignore
                source.Cancel()
                source.Dispose()
            | _ -> ())

    /// How many subscriptions run.
    member _.Count = lock gate (fun () -> running.Count)

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                for source in running.Values do
                    source.Cancel()
                    source.Dispose()

                running.Clear())

    override this.ToString() = $"following {this.Count} decisions"

/// The TUI as a client of the client protocol (spec §17): it follows the session (`session/subscribe`
/// and `session/context`), the grants log (`grants/pending`, `grants/subscribe`) and the session's
/// environment (`env/get`), and sends what the person does as commands. The same in process
/// (embedded mode) and over the local listener (`lem attach`).
[<RequireQualifiedAccess>]
module TuiClient =
    /// How the TUI introduces itself in `initialize`.
    let info: PeerInfo =
        {
            Name = Product.binaryName + "-tui"
            Version = Product.Version
        }

    /// The client's side of the connection: notifications of the session it follows become messages.
    let service (inbox: Inbox<Msg>) (following: Following) : Service<TuiEnv> =
        Service.create
            info
            [
                Handler.notification ClientProtocol.event (fun _ notice ->
                    Eff.ret (
                        if following.Shows notice.Session then
                            inbox.Post(Msg.Session notice.Item)
                    ))
                Handler.notification ClientProtocol.contextNotice (fun _ notice ->
                    Eff.ret (
                        if following.Shows notice.Session then
                            inbox.Post(Msg.Context notice.Item)
                    ))
                Handler.notification ClientProtocol.streamingNotice (fun _ notice ->
                    Eff.ret (
                        if following.Shows notice.Session then
                            inbox.Post(Msg.Streaming(notice.Turn, notice.Fresh, notice.Text, notice.Tool))
                    ))
                Handler.notification GrantsProtocol.event (fun _ notice -> Eff.ret (inbox.Post(Msg.Grant notice)))
                Handler.notification ClientProtocol.runEventNotice (fun _ notice ->
                    Eff.ret (inbox.Post(Msg.Run(notice.Run, notice.Item))))
                // The decision the decisions panel shows (T303a): its events and where its history in git is.
                Handler.notification Lem.Ledger.Host.LedgerProtocol.event (fun _ notice ->
                    Eff.ret (inbox.Post(Msg.DecisionEvent notice)))
                Handler.notification Lem.Ledger.Host.LedgerProtocol.gitStatus (fun _ statuses ->
                    Eff.ret (inbox.Post(Msg.DecisionsGit statuses)))
            ]

    let private env (environment: EnvSummary) : EnvInfo =
        {
            Id = environment.Id
            Name = environment.Name
            Provider = environment.Provider
            Phase = environment.Phase
            Warnings = environment.Warnings
            Sandbox = environment.Sandbox
            Branch = environment.Branch
            Variables = environment.Variables
        }

    let private approvalsOf (view: ApprovalsView) : ApprovalsInfo =
        {
            Mode = view.Mode
            Configured = view.Configured
            Sandbox = view.Sandbox
            Reason = view.Reason
        }

    let private infoOf (entry: SessionEntry) : SessionInfo =
        {
            Id = entry.Session
            Title = entry.Title
            Environment = entry.Environment
            Workspace = entry.Workspace
        }

    /// The session to show: created (with its environment, which may first ask for grants), or
    /// found.
    let private session (peer: Peer) (choice: SessionChoice) : Eff<TuiEnv, Result<SessionEntry, string>> =
        eff {
            let create (title: string option) =
                Rpc.call peer ClientProtocol.create { Session = None; Title = title }
                |> Eff.map (Result.mapError string)

            match choice with
            | SessionChoice.New title -> return! create title
            | SessionChoice.Resume id ->
                match! Rpc.call peer ClientProtocol.list () with
                | Error e -> return Error(string e)
                | Ok entries ->
                    match entries |> List.tryFind (fun e -> e.Session = id) with
                    | Some entry -> return Ok entry
                    | None -> return Error $"no session {id} on this host"
            | SessionChoice.Latest workspace ->
                match! Rpc.call peer ClientProtocol.list () with
                | Error e -> return Error(string e)
                | Ok entries ->
                    match entries |> List.filter (fun e -> e.Workspace = workspace) |> List.tryLast with
                    | Some entry -> return Ok entry
                    | None -> return! create None
        }

    /// Follows the grants log: the pending requests, then every event after them.
    let private grants (peer: Peer) (inbox: Inbox<Msg>) : Eff<TuiEnv, unit> =
        eff {
            match! Rpc.call peer GrantsProtocol.pending () with
            | Error e -> inbox.Post(Msg.Sent("grants/pending", Error(string e)))
            | Ok pending ->
                inbox.Post(Msg.GrantsPending pending)

                match! Rpc.call peer GrantsProtocol.subscribe { After = pending.Seq } with
                | Error e -> inbox.Post(Msg.Sent("grants/subscribe", Error(string e)))
                | Ok _ -> ()
        }

    /// Starts the session and follows it until cancelled (or its subscriptions end).
    let private follow
        (peer: Peer)
        (inbox: Inbox<Msg>)
        (following: Following)
        (choice: SessionChoice)
        : Eff<TuiEnv, unit> =
        eff {
            following.Session <- ""

            inbox.Post(
                Msg.Starting(
                    match choice with
                    | SessionChoice.Resume id -> "resuming " + id
                    | _ -> "creating the session and its environment"
                )
            )

            match! session peer choice with
            | Error reason -> inbox.Post(Msg.StartFailed reason)
            | Ok entry ->
                following.Session <- entry.Session
                inbox.Post(Msg.Started(infoOf entry))

                match! Rpc.call peer ClientProtocol.envGet { Id = entry.Environment } with
                | Ok summary -> inbox.Post(Msg.Env(env summary))
                | Error _ -> ()

                let subscribe: Eff<TuiEnv, unit> =
                    eff {
                        match! Rpc.call peer ClientProtocol.subscribe { Session = entry.Session; After = 0L } with
                        | Error e -> inbox.Post(Msg.Disconnected(string e))
                        | Ok _ -> ()
                    }

                let context: Eff<TuiEnv, unit> =
                    eff {
                        match! Rpc.call peer ClientProtocol.context { Session = entry.Session; After = 0L } with
                        | Error e -> inbox.Post(Msg.Disconnected(string e))
                        | Ok _ -> ()
                    }

                let! _ = Eff.all [ subscribe; context ]
                ()
        }

    /// A file a turn changed, as the TUI shows it.
    let private changedFile (change: Lem.Envd.FileChange) : ChangedFile =
        {
            Kind = string change.Kind
            Path = change.Path
        }

    let private sent (inbox: Inbox<Msg>) (what: string) (result: Result<'T, CallError<ClientError>>) =
        match result with
        | Ok _ -> inbox.Post(Msg.Sent(what, Ok()))
        | Error e -> inbox.Post(Msg.Sent(what, Error(string e)))

    /// Why a command of the ledger was refused, in a line: its typed error's message, else the call's error.
    let private ledgerProblem (error: CallError<Lem.Ledger.LedgerError>) : string =
        match error with
        | CallError.Failed e -> e.Message
        | other -> string other

    /// Sends one command and posts what came of it; `feeds` holds the decisions followed (T303a).
    let interpret (peer: Peer) (inbox: Inbox<Msg>) (feeds: DecisionFeeds) (cmd: Cmd) : Eff<TuiEnv, unit> =
        eff {
            match cmd with
            | Cmd.ListDecisions ->
                // Every status: the panel filters what it shows.
                match!
                    Rpc.call
                        peer
                        Lem.Ledger.Host.LedgerProtocol.list
                        {
                            Scope = None
                            Statuses = []
                            Stale = None
                        }
                with
                | Ok listed -> inbox.Post(Msg.Decisions listed.Decisions)
                | Error e -> inbox.Post(Msg.Sent("ledger/list", Error(ledgerProblem e)))
            | Cmd.LedgerWorkspace ->
                match! Rpc.call peer Lem.Ledger.Host.LedgerProtocol.workspace () with
                | Ok workspace -> inbox.Post(Msg.LedgerWorkspace workspace)
                // The header shows no branch without it.
                | Error _ -> ()
            | Cmd.GetDecision decision ->
                match! Rpc.call peer Lem.Ledger.Host.LedgerProtocol.get { Decision = decision } with
                | Ok view -> inbox.Post(Msg.DecisionView(decision, view))
                | Error e -> inbox.Post(Msg.Sent("ledger/get", Error(ledgerProblem e)))
            | Cmd.FollowDecision decision ->
                // Its events arrive as `ledger/event` (replayed from its first, then live) until the panel leaves
                // it: the subscription runs beside the commands that follow, in a scope of its own.
                let follow =
                    Rpc.call
                        peer
                        Lem.Ledger.Host.LedgerProtocol.subscribe
                        {
                            Decision = Some decision
                            After = Map.empty
                        }
                    |> Eff.ignore

                do!
                    fun (env: TuiEnv) ->
                        let token = feeds.Start(decision, env.Scope.Cancellation)

                        let running =
                            follow ((env :> IScopeWith<TuiEnv>).WithScope { env.Scope with Cancellation = token })

                        running.ContinueWith(fun (t: Threading.Tasks.Task) -> t.Exception |> ignore)
                        |> ignore

                        Threading.Tasks.Task.FromResult()
            | Cmd.UnfollowDecision decision -> feeds.Stop decision
            | Cmd.Decide command ->
                let! result =
                    match command with
                    | DecisionCommand.Settle p -> Rpc.call peer Lem.Ledger.Host.LedgerProtocol.settle p
                    | DecisionCommand.SetWhy p -> Rpc.call peer Lem.Ledger.Host.LedgerProtocol.setWhy p
                    | DecisionCommand.Reopen p -> Rpc.call peer Lem.Ledger.Host.LedgerProtocol.reopen p
                    | DecisionCommand.Discard p -> Rpc.call peer Lem.Ledger.Host.LedgerProtocol.discard p
                    | DecisionCommand.Promote p -> Rpc.call peer Lem.Ledger.Host.LedgerProtocol.promote p
                    | DecisionCommand.Resolve p -> Rpc.call peer Lem.Ledger.Host.LedgerProtocol.resolveConflict p

                inbox.Post(Msg.Decided(command, result |> Result.map ignore |> Result.mapError ledgerProblem))
            | Cmd.Prompt(session, key, text, mode) ->
                let! result =
                    Rpc.call
                        peer
                        ClientProtocol.prompt
                        {
                            Session = session
                            Key = key
                            Text = text
                            Mode = mode
                        }

                sent inbox (string mode) result
            | Cmd.Interrupt(session, key) ->
                let! result = Rpc.call peer ClientProtocol.interrupt { Session = session; Key = key }
                sent inbox "interrupt" result
            | Cmd.Answer(session, key, request, answer) ->
                match!
                    Rpc.call
                        peer
                        ClientProtocol.answer
                        {
                            Session = session
                            Key = key
                            Request = request
                            Answer = answer
                        }
                with
                | Ok _ -> ()
                | Error e -> inbox.Post(Msg.AnswerFailed(request, string e))
            | Cmd.Settle(card, settle) ->
                match! Rpc.call peer Lem.Ledger.Host.LedgerProtocol.settle settle with
                | Ok _ -> inbox.Post(Msg.CardDecided card)
                | Error e -> inbox.Post(Msg.AnswerFailed(card, string e))
            | Cmd.Discard(card, discard) ->
                match! Rpc.call peer Lem.Ledger.Host.LedgerProtocol.discard discard with
                | Ok _ -> inbox.Post(Msg.CardDecided card)
                | Error e -> inbox.Post(Msg.AnswerFailed(card, string e))
            | Cmd.GetDraft(card, decision) ->
                match! Rpc.call peer Lem.Ledger.Host.LedgerProtocol.get { Decision = decision } with
                | Ok { State = { Decision = Some record } } -> inbox.Post(Msg.Drafted(card, List.tryLast record.Drafts))
                | Ok _ -> inbox.Post(Msg.Drafted(card, None))
                // The card works without it: it shows no draft.
                | Error _ -> ()
            | Cmd.AnswerGrant(request, answer) ->
                match! Rpc.call peer GrantsProtocol.answer { Request = request; Answer = answer } with
                | Ok _ -> ()
                | Error e -> inbox.Post(Msg.AnswerFailed("grant/" + request.Value, string e))
            | Cmd.ListGrants all ->
                match! Rpc.call peer GrantsProtocol.list { All = all } with
                | Ok listed -> inbox.Post(Msg.GrantList(all, listed))
                | Error e -> inbox.Post(Msg.Sent("grants/list", Error(string e)))
            | Cmd.RevokeGrant revoke ->
                let! result = Rpc.call peer GrantsProtocol.revoke revoke

                let result =
                    result
                    |> Result.mapError (fun error ->
                        match error with
                        | CallError.Failed e -> e.Message
                        | other -> string other)

                inbox.Post(Msg.GrantRevoked(revoke.Grant, result))
            | Cmd.Override(session, key, set) ->
                let! result =
                    Rpc.call
                        peer
                        ClientProtocol.overrides
                        {
                            Session = session
                            Key = key
                            Set = set
                            Unset = []
                        }

                sent inbox "override" result
            | Cmd.StartGoal(session, key, objective, verify) ->
                let noLimits: Lem.Runs.Budget =
                    {
                        Usd = None
                        Tokens = None
                        Steps = None
                        WallSeconds = None
                    }

                let goal: Lem.Goals.GoalSpec =
                    {
                        Objective = objective
                        Verify = [ Lem.Goals.Check.Command("verify", verify, 0) ]
                        Protect = []
                        Notes = []
                        Agent = "implementer"
                        Context = Lem.Goals.GoalContext.FreshHandoff
                        Stop = Lem.Goals.StopRules.Defaults
                        Budget = noLimits
                        Iteration = noLimits
                        Commit = None
                    }

                let! result =
                    Rpc.call
                        peer
                        ClientProtocol.goalStart
                        {
                            Key = key
                            Goal = goal
                            Session = session
                        }

                sent inbox "goal" result
            | Cmd.ListRuns ->
                match! Rpc.call peer ClientProtocol.runList () with
                | Ok runs ->
                    inbox.Post(
                        Msg.RunList(
                            runs
                            |> List.map (fun r ->
                                {
                                    Run = r.Entry.Run
                                    Kind = r.Entry.Kind
                                    Title = r.Entry.Title
                                    Workspace = r.Entry.Workspace
                                    Session = r.Entry.Session
                                    Status = r.Status
                                    Usd = r.Usd
                                    CreatedAt = r.CreatedAt
                                    EndedAt = r.EndedAt
                                    Waiting = r.Waiting
                                    Note = r.Note
                                }
                                : RunListItem)
                        )
                    )
                | Error e -> inbox.Post(Msg.Sent("runs", Error(string e)))
            | Cmd.FollowRun run ->
                // As for a workflow started here: its events arrive as `run/event` while the subscription lasts.
                let follow =
                    Rpc.call peer ClientProtocol.runSubscribe { Run = run; After = 0L }
                    |> Eff.ignore

                do!
                    fun env ->
                        let running = follow env

                        running.ContinueWith(fun (t: Threading.Tasks.Task) -> t.Exception |> ignore)
                        |> ignore

                        Threading.Tasks.Task.FromResult()
            | Cmd.ControlRun(run, action, key) ->
                let control: Lem.Host.ControlRun = { Run = run; Key = key; Reason = None }

                let method =
                    match action with
                    | "pause" -> ClientProtocol.runPause
                    | "resume" -> ClientProtocol.runResume
                    | _ -> ClientProtocol.runCancel

                let! result = Rpc.call peer method control
                sent inbox ("run " + action) (result |> Result.map ignore)
            | Cmd.AnswerRun(run, gate, approve) ->
                let! result =
                    Rpc.call
                        peer
                        ClientProtocol.runAnswer
                        {
                            Run = run
                            Gate = gate
                            Approve = approve
                            Reason = None
                        }

                sent inbox "run/answer" (result |> Result.map ignore)
            | Cmd.ExtendRun(run, key, usd, steps) ->
                let! result =
                    Rpc.call
                        peer
                        ClientProtocol.runExtendBudget
                        {
                            Run = run
                            Key = key
                            Increase =
                                { Lem.Runs.Budget.unlimited with
                                    Usd = usd
                                    Steps = steps
                                }
                            Reason = None
                        }

                sent inbox "run/extendBudget" (result |> Result.map ignore)
            | Cmd.RelaunchRun(run, key)
            | Cmd.ForkRun(run, _, key) as command ->
                let! result =
                    match command with
                    | Cmd.ForkRun(_, step, _) ->
                        Rpc.call peer ClientProtocol.runFork { Run = run; Key = key; Step = step }
                    | _ -> Rpc.call peer ClientProtocol.runRelaunch { Run = run; Key = key; Budget = None }

                match result with
                | Error e -> inbox.Post(Msg.Sent("run " + run, Error(string e)))
                | Ok entry ->
                    // The new run opens in the runs panel and is followed, as a workflow started here is.
                    inbox.Post(Msg.RunStarted(entry.Run, entry.Title))

                    let follow =
                        Rpc.call peer ClientProtocol.runSubscribe { Run = entry.Run; After = 0L }
                        |> Eff.ignore

                    do!
                        fun env ->
                            let running = follow env

                            running.ContinueWith(fun (t: Threading.Tasks.Task) -> t.Exception |> ignore)
                            |> ignore

                            Threading.Tasks.Task.FromResult()
            | Cmd.ListWorkflows ->
                match! Rpc.call peer ClientProtocol.workflowList () with
                | Ok catalog ->
                    inbox.Post(
                        Msg.Workflows(
                            catalog.Workflows
                            |> List.map (fun w ->
                                {
                                    Name = w.Name
                                    Description = w.Description |> Option.defaultValue ""
                                    Inputs =
                                        w.Inputs
                                        |> List.map (fun i ->
                                            {
                                                Name = i.Name
                                                Type = i.Type
                                                Description = i.Description |> Option.defaultValue ""
                                                Default = i.Default
                                            })
                                    Command = w.Command
                                })
                        )
                    )
                | Error e -> inbox.Post(Msg.Sent("workflow/list", Error(string e)))
            | Cmd.StartWorkflow(session, key, name, inputs) ->
                match!
                    Rpc.call
                        peer
                        ClientProtocol.workflowStart
                        {
                            Key = key
                            Workflow = Json.String name
                            Inputs = inputs
                            Session = session
                        }
                with
                | Error e -> inbox.Post(Msg.Sent("workflow " + name, Error(string e)))
                | Ok entry ->
                    inbox.Post(Msg.WorkflowStarted(entry.Run, name))

                    // Its events arrive as `run/event` notifications for as long as the subscription
                    // lasts: it runs beside the commands that follow, until the TUI's scope ends.
                    let follow =
                        Rpc.call peer ClientProtocol.runSubscribe { Run = entry.Run; After = 0L }
                        |> Eff.ignore

                    do!
                        fun env ->
                            let running = follow env

                            running.ContinueWith(fun (t: Threading.Tasks.Task) -> t.Exception |> ignore)
                            |> ignore

                            Threading.Tasks.Task.FromResult()
            | Cmd.ListAgents session ->
                match! Rpc.call peer ClientProtocol.agentList { Session = session } with
                | Ok agents ->
                    inbox.Post(
                        Msg.Agents(
                            agents
                            |> List.map (fun a ->
                                {
                                    Name = a.Name
                                    Description = a.Description
                                    Input = a.Input
                                    Output = a.Output
                                })
                        )
                    )
                | Error _ -> ()
            | Cmd.ListSessions ->
                match! Rpc.call peer ClientProtocol.list () with
                | Ok entries -> inbox.Post(Msg.Sessions(entries |> List.map infoOf))
                | Error e -> inbox.Post(Msg.Sent("sessions", Error(string e)))
            | Cmd.Approvals session ->
                match! Rpc.call peer ClientProtocol.approvals { Session = session } with
                | Ok view -> inbox.Post(Msg.Approvals(approvalsOf view, false))
                | Error _ -> ()
            | Cmd.SetApprovals(session, mode) ->
                let mode =
                    match mode with
                    | "yolo" -> ApprovalSwitch.Yolo
                    | "auto" -> ApprovalSwitch.Auto
                    | _ -> ApprovalSwitch.Ask

                match! Rpc.call peer ClientProtocol.setApprovals { Session = session; Mode = mode } with
                | Ok view -> inbox.Post(Msg.Approvals(approvalsOf view, true))
                | Error(CallError.Failed(ClientError.Invalid reasons)) ->
                    inbox.Post(Msg.Sent("approvals", Error(String.concat "; " reasons)))
                | Error e -> inbox.Post(Msg.Sent("approvals", Error(string e)))
            | Cmd.Changes(session, turn) ->
                match!
                    Rpc.call
                        peer
                        ClientProtocol.changes
                        {
                            Session = session
                            Turn = Some turn
                            Expect = None
                        }
                with
                | Ok changes ->
                    inbox.Post(
                        Msg.Changes
                            {
                                Turn = turn
                                Files = changes.Files |> List.map changedFile
                                Added = changes.Added
                                Removed = changes.Removed
                                Patch = changes.Patch
                                Truncated = changes.Truncated
                            }
                    )
                // A host or workspace without snapshots has no changes to show.
                | Error _ -> ()
            | Cmd.PreviewUndo(session, turn)
            | Cmd.Undo(session, turn, _) as command ->
                let expect =
                    match command with
                    | Cmd.Undo(_, _, tree) -> Some tree
                    | _ -> None

                match!
                    Rpc.call
                        peer
                        ClientProtocol.undo
                        {
                            Session = session
                            Turn = Some turn
                            Expect = expect
                        }
                with
                | Ok undo when undo.Applied -> inbox.Post(Msg.Undone(turn, undo.Revert.Length))
                | Ok undo ->
                    inbox.Post(
                        Msg.UndoPreview
                            {
                                Turn = turn
                                Tree = undo.Tree
                                Revert = undo.Revert |> List.map changedFile
                                Kept = undo.Kept |> List.map changedFile
                            }
                    )
                | Error(CallError.Failed(ClientError.Rejected(code, message))) ->
                    inbox.Post(Msg.UndoFailed(turn, code, message))
                | Error e -> inbox.Post(Msg.UndoFailed(turn, "failed", string e))
            // Switching sessions is the loop's (`run`).
            | Cmd.NewSession
            | Cmd.OpenSession _
            | Cmd.Redraw
            | Cmd.Quit -> ()
        }

    /// Waits until the scope is cancelled.
    let private untilCancelled: Eff<TuiEnv, unit> =
        fun env ->
            let waiting =
                Threading.Tasks.TaskCompletionSource(Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)

            let registration =
                env.Scope.Cancellation.Register(fun () -> waiting.TrySetCanceled env.Scope.Cancellation |> ignore)

            task {
                use _ = registration
                do! waiting.Task
            }

    /// Runs the TUI on a connection until the person quits: the loop, the session's start and
    /// subscriptions, and the end of the connection. Gives the last model.
    let run
        (peer: Peer)
        (inbox: Inbox<Msg>)
        (following: Following)
        (choice: SessionChoice)
        (start: Model)
        : Eff<TuiEnv, Model> =
        eff {
            let final = ref start
            let switches = Switches()
            use feeds = new DecisionFeeds()

            let handle (cmd: Cmd) : Eff<TuiEnv, unit> =
                match cmd with
                | Cmd.NewSession ->
                    switches.Post(SessionChoice.New None)
                    Eff.ret ()
                | Cmd.OpenSession id ->
                    switches.Post(SessionChoice.Resume id)
                    Eff.ret ()
                | other -> interpret peer inbox feeds other

            let loop: Eff<TuiEnv, unit> =
                Runtime.run inbox handle start |> Eff.map (fun model -> final.Value <- model)

            // The next switch the person asks for.
            let switched: Eff<TuiEnv, SessionChoice option> =
                fun env ->
                    task {
                        // Eff.race waits for every branch: this one ends when the scope does.
                        let! choice = switches.Next.WaitAsync env.Scope.Cancellation
                        switches.Take()
                        return Some choice
                    }

            // One session at a time: a switch ends following the one shown and starts the next.
            let following: Eff<TuiEnv, unit> =
                eff {
                    let mutable current = choice
                    let mutable going = true

                    while going do
                        let shown: Eff<TuiEnv, SessionChoice option> =
                            eff {
                                do! follow peer inbox following current
                                // The subscriptions ended (the host stopped): the TUI stays until the
                                // person quits or switches.
                                do! untilCancelled
                                return None
                            }

                        match! Eff.race [ shown; switched ] with
                        | Some next -> current <- next
                        | None -> going <- false
                }

            // The connection's end, or the scope's.
            let ended: Eff<TuiEnv, unit> =
                fun env ->
                    task {
                        let cancelled =
                            Threading.Tasks.TaskCompletionSource(
                                Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        use _ =
                            env.Scope.Cancellation.Register(fun () -> cancelled.TrySetResult() |> ignore)

                        let! first =
                            Threading.Tasks.Task.WhenAny(peer.Completion :> Threading.Tasks.Task, cancelled.Task)

                        if first <> cancelled.Task then
                            inbox.Post(Msg.Disconnected(string peer.Completion.Result))
                            do! untilCancelled env
                    }

            do! Eff.race [ loop; Eff.all [ grants peer inbox; following ] |> Eff.ignore; ended ]
            return final.Value
        }
