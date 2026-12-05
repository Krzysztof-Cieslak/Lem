namespace Lem.CodeAct

open System
open System.Threading
open System.Threading.Tasks
open Lem.Contracts
open Lem.Effects
open Lem.Kernel
open Lem.Envd
open Lem.Interpreters
open Lem.Sdk
open Lem.Sessions
open Lem.Prompt

/// How a session's kernels start (spec §6.2): the interpreter, in the environment the kernel runs in.
[<NoEquality; NoComparison>]
type Interpreter<'K> =
    {
        /// The cells' language, as the `cell` tool names it (`TypeScript`).
        Language: string
        /// The interpreter's prompt for a prompt style (`codeact.prompt.style`) and a binding surface:
        /// its prompt pack for the style, with the declarations.
        Prompt: PromptStyle -> BindingSurface -> string
        /// Starts a kernel: the host's side of the protocol, the `initialize` setup and the bridge's
        /// surface, and the launch's number in the session (each launch gets fresh owned directories).
        Start: StartKernel<'K> -> Eff<'K, Result<Kernel, string>>
        /// What each launch's kernel starts from, for an interpreter from a provider (`ofProvider`):
        /// record and replay journal it, so that replay starts the same kernels (docs/modules/replay.md).
        Launches: (int -> InterpreterSession) option
    }

    override this.ToString() = $"interpreter ({this.Language})"

and [<NoEquality; NoComparison>] StartKernel<'K> =
    {
        Host: KernelHost<'K>
        Setup: KernelSetup
        Surface: BindingSurface
        Launch: int
    }

    override this.ToString() = $"start kernel (launch {this.Launch})"

/// A session's hands (spec §3): the environment its kernel runs in and its bindings act on.
[<NoEquality; NoComparison>]
type Hands<'K> =
    {
        /// The environment's capabilities (shell, files, envd's file operations, the clock). Kernels
        /// live in its scope, across turns: a turn's interrupt stops cells, not kernels.
        Env: 'K
        /// The workspace, absolute in the environment's syntax.
        Workspace: string
        /// The environment's operating system.
        Os: Os
        /// The variables commands get (`CoreSettings.CommandEnv`).
        CommandEnv: EnvVars
        Interpreter: Interpreter<'K>
        /// Checked before every host call, from cells and direct tools alike: `Error` refuses it (e.g.
        /// `Denied`); `Ok` lets it run, with what no grant in force allowed (`Approval`s: auto approvals
        /// or a person's answer). `GrantGuard.attach` adds the grants log's checks for the turn.
        Guard: HostCall -> Eff<'K, Result<Approval list, HostCallError>>
        /// The workspace's snapshots (envd's), if the environment has them: each step records the
        /// workspace before its actions, so a call in doubt after a crash shows what changed.
        Snapshots: Snapshots option
        /// The root of the environment's blob store where it keeps blobs as files (`EnvLayout.blobs`):
        /// output the bindings cut names its files (`CoreSettings.BlobRoot`).
        BlobRoot: string option
        /// The policy processes start under, when a sandbox driver confines them (spec §9.1): the
        /// prompt tells the model what the sandbox keeps from it (`Instructions.sandbox`).
        Sandbox: SandboxPolicy option
        /// The variables a person chose for the environment's commands (T138), by name: the prompt
        /// says which are set and which were left out (`Instructions.variables`).
        Variables: HandsVariable list
        /// The environment's background jobs (T143): the composition root's `LiveJobs`, which tells
        /// sessions when their jobs end; a recording journals what they answered, as the guard's
        /// decisions, and replay answers from the journal (`Jobs.none`: no jobs).
        Jobs: Jobs<'K>
        /// The agents the session may invoke and the bindings its own agent may use (T213): an agent's
        /// session declares only those (`Agents.none`: every binding, no agents).
        Agents: Agents<'K>
    }

    override this.ToString() = $"hands ({this.Workspace})"

/// What the step journal sees of a session's kernel (docs/modules/codeact.md, "Crash recovery"): host
/// calls before they run and how they ended, and the output cells stream.
[<NoEquality; NoComparison>]
type Watch<'K> =
    {
        /// Before a host call runs (after the guard allowed it, with how): a number for `Called`, if it
        /// was journaled.
        Calling: HostCall -> Approval list -> Eff<'K, int option>
        Called: int -> Result<Value, HostCallError> -> Eff<'K, unit>
        Output: CellOutput -> Eff<'K, unit>
        /// A journaled host call's command as it runs (T205d): its process id once spawned, then what it
        /// printed.
        Progress: int -> int option -> string -> Eff<'K, unit>
    }

    override _.ToString() = "watch"

/// What a session's kernels need from the step journal: launch numbers that go on after the host
/// restarted, how kernels ended, and the values kept for `recall`.
[<NoEquality; NoComparison>]
type KernelJournal<'K> =
    {
        /// The last launch the session journaled (0: none) and how it ended, if the journal says:
        /// read before its first launch here.
        LastLaunch: Eff<'K, int * KernelEnd option>
        /// Journals a launch before the kernel starts.
        Launching: int -> Eff<'K, unit>
        /// Journals how a launch ended, before the launch that replaces it.
        Ended: KernelEnded -> Eff<'K, unit>
        /// Puts at most this many kept values back into a new kernel (`Out[cell]`); the cells restored.
        Restore: int -> Kernel -> Eff<'K, string list>
    }

    override _.ToString() = "kernel journal"

[<RequireQualifiedAccess>]
module Watch =
    /// Sees nothing.
    let none<'K> : Watch<'K> =
        {
            Calling = fun _ _ -> Eff.ret None
            Called = fun _ _ -> Eff.unit
            Output = fun _ -> Eff.unit
            Progress = fun _ _ _ -> Eff.unit
        }

[<RequireQualifiedAccess>]
module KernelJournal =
    /// No journal: launches count from 1 in this process, nothing is restored.
    let none<'K> : KernelJournal<'K> =
        {
            LastLaunch = Eff.ret (0, None)
            Launching = fun _ -> Eff.unit
            Ended = fun _ -> Eff.unit
            Restore = fun _ _ -> Eff.ret []
        }

/// Interpreters from providers (`lem.interpreter.bun-ts`, …).
[<RequireQualifiedAccess>]
module Interpreter =
    /// An interpreter provider's prompt for a prompt style and a binding surface.
    let prompt (provider: InterpreterProvider) (style: PromptStyle) (surface: BindingSurface) : string =
        PromptPack.render (provider.PromptPack style) (provider.Bindings surface)

    /// An interpreter provider's kernels, prepared and started in the environment (`Interpreter.start`):
    /// `session` gives each launch its own owned directories.
    let ofProvider<'K when 'K :> IFs and 'K :> IShell and 'K :> IClock and 'K :> IScopeWith<'K>>
        (options: KernelOptions)
        (session: int -> InterpreterSession)
        : Interpreter<'K> =
        let provider = (session 1).Provider

        {
            Language = provider.Language
            Prompt = prompt provider
            Start =
                fun start ->
                    Lem.Interpreters.Interpreter.start
                        options
                        start.Host
                        start.Setup
                        (session start.Launch)
                        start.Surface
                    |> EffResult.mapError string
            Launches = Some session
        }

/// The checks a turn's result must pass besides its codec (spec §4.3 `Ensure`, §4.5).
[<RequireQualifiedAccess>]
module Ensure =
    let private at (segments: PathSegment list) message =
        Issue.at (PathSegment.Key "result" :: segments) message

    /// `done` says what was done.
    let summary (result: TurnResult) : Issue list =
        match result with
        | TurnResult.Done(summary, _, _) when String.IsNullOrWhiteSpace summary ->
            [ at [ PathSegment.Key "summary" ] "the summary must say what was done" ]
        | _ -> []

    /// `done` points to evidence, when the policy requires it.
    let evidence (policy: EvidencePolicy) (result: TurnResult) : Issue list =
        match policy, result with
        | EvidencePolicy.Required, TurnResult.Done(_, [], _) ->
            [
                at
                    [ PathSegment.Key "evidence" ]
                    "a done result must list evidence: what you ran or checked, and what it showed"
            ]
        | _ -> []

    /// `needInput` names open requests the session waits for (as input).
    let requests (state: SessionState) (result: TurnResult) : Issue list =
        match result with
        | TurnResult.NeedInput ids ->
            let waiting =
                state.Requests
                |> List.filter (fun r -> r.Request.Reply = Reply.AsInput)
                |> List.map (fun r -> r.Request.Id)

            ids
            |> List.indexed
            |> List.filter (fun (_, id) -> not (List.contains id waiting))
            |> List.map (fun (i, id) ->
                at
                    [ PathSegment.Key "requests"; PathSegment.Index i ]
                    $"{Json.quote id} is not an open request; to ask the user, reply with your question as plain text instead")
        | _ -> []

    /// `waiting` names jobs of the session that run (T143): `check` says why a job cannot be waited
    /// for (`SessionJobs.Check`: not the session's, or ended already).
    let jobs (check: string -> string option) (result: TurnResult) : Issue list =
        match result with
        | TurnResult.Waiting(ids, _) ->
            ids
            |> List.indexed
            |> List.choose (fun (i, id) ->
                check id
                |> Option.map (fun reason -> at [ PathSegment.Key "jobs"; PathSegment.Index i ] reason))
        | _ -> []

    /// Every check for a turn.
    let all
        (policy: EvidencePolicy)
        (state: SessionState)
        (check: string -> string option)
        : (TurnResult -> Issue list) list =
        [ summary; evidence policy; requests state; jobs check ]

/// How a cell ended: the kernel's result, the result `finish` accepted in it, and what it read.
type CellRecord =
    {
        Result: Result<CellResult, KernelFailure>
        /// The result `finish` accepted in this cell, if it did.
        Finished: TurnResult option
        /// The files the cell read through the bridge, and those the kernel reported reading (T205c).
        Reads: Reads
        /// What the cell did, in words for people (T205c): the first `Receipt.MaxActivity`, in order.
        Activity: ActivityLine list
        /// What the cell's host calls returned, in order: its receipt shows a value the cell ends with
        /// as its binding's result when it is one of them (T203a).
        Returned: Returned list
        /// The kernel ended during the cell or right after it, and how: the next cell starts a new one.
        Ended: KernelEnd option
        /// The cell's host calls the guard had not answered when the cell ended, in the order they came:
        /// they were waiting for a person's approval, and a cell that was stopped stopped them too.
        Waiting: HostCall list
    }

    override this.ToString() = $"cell record ({this.Reads})"

/// Commands a cell runs (`shell.run`) and its waits for background jobs (`jobs.wait`, T143) share its
/// timeout (T141): kernels stop a cell's clock while one of its host calls is in flight, so that a
/// person's wait for a grant never counts, and the host bounds these calls instead (a wait for a process
/// is the cell's time, not a person's). Their time counts from after the guard: approval waits never
/// do. Pure.
[<RequireQualifiedAccess>]
module CellCommands =
    /// The bindings whose calls share the cell's timeout: each takes `timeoutMs` in its second
    /// argument's options.
    let Bindings: string list = [ "shell.run"; "jobs.wait" ]

    /// What is left of a cell's timeout for its commands once they ran for `spent`: `None` once used up.
    let remaining (timeoutMs: int) (spent: TimeSpan) : int option =
        let left = int64 timeoutMs - int64 (Math.Ceiling spent.TotalMilliseconds)
        if left >= 1L then Some(int left) else None

    /// The call with its options' `timeoutMs` at most `limit`: added when it has none, lowered when it is
    /// longer. Arguments that do not decode are left for the binding to refuse.
    let bound (limit: int) (call: HostCall) : HostCall =
        let limited = Json.int limit

        let options (members: (string * Json) list) =
            match members |> List.tryFind (fun (name, _) -> name = "timeoutMs") with
            | None -> members @ [ "timeoutMs", limited ]
            | Some(_, Json.Null) ->
                members
                |> List.map (fun (name, value) -> if name = "timeoutMs" then name, limited else name, value)
            | Some(_, Json.Number own) ->
                match JsonNumber.tryToInt64 own with
                | Some ms when ms > int64 limit ->
                    members
                    |> List.map (fun (name, value) -> if name = "timeoutMs" then name, limited else name, value)
                | _ -> members
            | Some _ -> members

        match call.Args with
        | [ command ]
        | [ command; Value.Inline Json.Null ] ->
            { call with
                Args = [ command; Value.Inline(Json.Object [ "timeoutMs", limited ]) ]
            }
        | [ command; Value.Inline(Json.Object members) ] ->
            { call with
                Args = [ command; Value.Inline(Json.Object(options members)) ]
            }
        | _ -> call

    /// A command (or wait) refused because the cell's commands and waits used up its timeout.
    let usedUp (timeoutMs: int) : HostCallError =
        HostCallError.Failed(
            "cellTimeout",
            $"not run: this cell's commands and waits already ran for its whole timeout ({timeoutMs} ms); run it in a cell of its own",
            None
        )

/// The cell running in a session's kernel: what its host calls and `finish` are attributed to.
type private RunningCell(id: string, timeoutMs: int option) =
    let mutable entered = 0
    member val Id = id
    /// The cell's `timeoutMs`, which its commands and waits share.
    member val TimeoutMs = timeoutMs
    member val Reads = Reads.none with get, set
    member val Returned: Returned list = [] with get, set
    member val Finished: TurnResult option = None with get, set
    /// How long its commands and waits ran.
    member val Spent = TimeSpan.Zero with get, set
    /// Its host calls in the guard: numbered as they enter.
    member val Guarded: (int * HostCall) list = [] with get, set
    /// What it did, in words for people (T205c), numbered in the order its host calls and the kernel's
    /// reports came: concurrent calls end in timing order, which replay must not see.
    member val Activity: (int * ActivityLine) list = [] with get, set
    member val private Order = 0 with get, set

    /// The next place in the order of what the cell does.
    member this.Next() : int =
        this.Order <- this.Order + 1
        this.Order

    /// Notes an activity line at a place.
    member this.Act(order: int, line: ActivityLine) =
        this.Activity <- this.Activity @ [ order, line ]

    /// A host call enters the guard; its number.
    member this.Enter(call: HostCall) : int =
        entered <- entered + 1
        this.Guarded <- this.Guarded @ [ entered, call ]
        entered

    /// The guard answered the call.
    member this.Answered(number: int) =
        this.Guarded <- this.Guarded |> List.filter (fun (n, _) -> n <> number)

/// A session's kernel across turns (spec §6.5: kept across turns, restarted when it dies, with Jupyter
/// semantics), and the host's side of its protocol: the bridge's bindings for the current turn's
/// settings (content exclusions included) behind the hands' guard, provenance of what cells read, and
/// `finish` validated by the turn result's codec and the turn's checks. One turn at a time uses it.
[<Sealed>]
type SessionKernel<'K
    when 'K :> IShell
    and 'K :> IFs
    and 'K :> IFsOps
    and 'K :> Lem.Store.IBlobs
    and 'K :> IIds
    and 'K :> IClock
    and 'K :> IScopeWith<'K>>
    (
        session: string,
        watch: Watch<'K>,
        journal: KernelJournal<'K>,
        groups: (string * string) list,
        extra: CoreSettings -> HostBinding<'K> list
    ) =
    let gate = obj ()
    let turns = new SemaphoreSlim(1, 1)
    // The live kernel and its launch.
    let mutable kernel: (Kernel * int) option = None
    // The last launch's number: from the journal before the first launch in this process.
    let mutable launches: int option = None
    // How the last launch here ended, once the host knows (journaled then): a cell found it gone, the
    // host killed it, or it did not start.
    let mutable ended: KernelEnd option = None
    let mutable settings: CoreSettings option = None
    let mutable checks: (TurnResult -> Issue list) list = [ Ensure.summary ]
    let mutable running: RunningCell option = None
    // The working directory of the live kernel's host calls (T147): the workspace with each launch.
    let mutable dir = WorkingDir.Workspace
    // The working directory the last launch dropped (the workspace if none).
    let mutable dropped = WorkingDir.Workspace
    // The bindings the session's agent may use (T213): the kernel declares no others.
    let mutable allowed: string list option = None

    // The current turn's guard: a kernel outlives the turn that started it.
    let mutable guard: HostCall -> Eff<'K, Result<Approval list, HostCallError>> =
        fun _ -> EffResult.error (HostCallError.Denied "no turn is running in this session")

    let finishing: Finishing<'K> =
        {
            Schema = Codecs.turnResult.Schema
            Validate =
                fun finish ->
                    let cell, ensure = lock gate (fun () -> running, checks)

                    match cell with
                    | Some cell when finish.CellId.IsNone || finish.CellId = Some cell.Id ->
                        match KernelProtocol.Finish.validate Codecs.turnResult ensure finish with
                        | Ok result ->
                            lock gate (fun () -> cell.Finished <- Some result)
                            EffResult.ok ()
                        | Error rejected -> EffResult.error rejected
                    | _ ->
                        EffResult.error
                            {
                                Issues =
                                    [
                                        Issue.create
                                            "finish was called outside the running cell: call it from the cell that ends the turn"
                                    ]
                            }
        }

    /// `cd(path?)` and `cwd()` (T147): the working directory, set from a cell. `cd`'s path arrives
    /// already joined to the current directory (`WorkingDir.rewrite`).
    let workingDir (current: CoreSettings) : HostBinding<'K> list =
        [
            HostBinding.create1
                "cd"
                "Sets the working directory: relative paths, searches and commands of later calls resolve against it, and their results show paths relative to it, until the kernel restarts. Returns it relative to the workspace; without a path, the workspace again."
                (Arg.withDefault
                    "path"
                    "A directory inside the workspace, relative to the working directory."
                    "."
                    Codec.string)
                Codec.string
                (fun path ->
                    let target = WorkingDir.join current.Os WorkingDir.Workspace path

                    if not (WorkingDir.inside current.Os target) then
                        EffResult.error (
                            HostCallError.Failed(
                                "outsideWorkspace",
                                $"{path} is outside the workspace: the working directory stays inside it",
                                None
                            )
                        )
                    else
                        eff {
                            match! Fs.stat (CoreBindings.resolve current target) with
                            | Ok entry when entry.Kind = EntryKind.Directory ->
                                lock gate (fun () -> dir <- target)
                                return Ok target
                            | Ok entry ->
                                return
                                    Error(
                                        HostCallError.Failed(
                                            "notADirectory",
                                            $"{target} is a {entry.Kind}, not a directory",
                                            None
                                        )
                                    )
                            | Error e -> return Error(CoreBindings.fsFailed e)
                        })
            HostBinding.create0
                "cwd"
                "The working directory, relative to the workspace (. for the workspace itself)."
                Codec.string
                (fun () -> EffResult.ok (lock gate (fun () -> dir)))
        ]

    let bindings (current: CoreSettings) : HostBinding<'K> list =
        let allow = lock gate (fun () -> allowed)

        CoreBindings.all current @ workingDir current @ extra current
        |> List.filter (fun binding -> Agents.allows allow binding.Decl.Path)

    let bridge (current: CoreSettings) : Bridge<'K> =
        Bridge.create finishing
        |> Bridge.add (CoreBindings.groups @ groups) (bindings current)

    let current () =
        lock gate (fun () ->
            match settings with
            | Some s -> s
            | None -> invalidOp "No turn is running in this session's kernel.")

    let record (call: HostCall) (result: Result<Value, HostCallError>) =
        match call.Binding, result with
        | "fs.read", Ok value ->
            match Value.decode CoreBindings.Codecs.fileText value with
            | Ok file ->
                lock gate (fun () ->
                    match running with
                    | Some cell when call.CellId = Some cell.Id -> cell.Reads <- Reads.add file.Path cell.Reads
                    | _ -> ())
            | Error _ -> ()
        | ("fs.edit" | "fs.editRange"), Ok value ->
            match Value.decode CoreBindings.Codecs.edited value with
            | Ok edited ->
                lock gate (fun () ->
                    match running with
                    | Some cell when call.CellId = Some cell.Id -> cell.Reads <- Reads.add edited.Path cell.Reads
                    | _ -> ())
            | Error _ -> ()
        | _ -> ()

    // The result as the cell got it (paths relative to `here`, T147): its receipt shows it if the cell
    // ends with it.
    let returned (call: HostCall) (here: string) (result: Result<Value, HostCallError>) =
        match result with
        | Ok(Value.Inline json) ->
            let returned = Returned.ofResult call.Binding here json

            lock gate (fun () ->
                match running with
                | Some cell when call.CellId = Some cell.Id -> cell.Returned <- cell.Returned @ [ returned ]
                | _ -> ())
        | _ -> ()

    /// A session's kernel without a step journal (launches count from 1 in this process).
    new(session: string) = SessionKernel<'K>(session, Watch.none, KernelJournal.none, [], (fun _ -> []))

    member _.Session = session

    /// The number of the last kernel this session started (journaled launches included).
    member _.Launches = lock gate (fun () -> launches |> Option.defaultValue 0)

    /// The working directory of the kernel's host calls, relative to the workspace (`.`: the
    /// workspace itself, as with each new kernel).
    member _.WorkingDir = lock gate (fun () -> dir)

    /// The working directory the latest new kernel dropped (`.`: none, or the workspace).
    member _.DroppedWorkingDir = lock gate (fun () -> dropped)

    /// The live kernel, if any.
    member _.Kernel = lock gate (fun () -> kernel |> Option.map fst)

    /// Waits until no other turn uses the kernel (an interrupted one may still be stopping its cell),
    /// then holds it; dispose the result to release it.
    member _.Enter<'E when 'E :> IScope>() : Eff<'E, IDisposable> =
        fun env ->
            task {
                do! turns.WaitAsync env.Scope.Cancellation

                return
                    { new IDisposable with
                        member _.Dispose() = turns.Release() |> ignore
                    }
            }

    /// Starts a turn: the bindings' settings and the checks of its result.
    member _.Begin(core: CoreSettings, ensure: (TurnResult -> Issue list) list) =
        lock gate (fun () ->
            settings <- Some core
            checks <- ensure)

    /// The surface the bridge declares (for the interpreter's prompt), with these settings.
    member _.Surface(core: CoreSettings) : BindingSurface = Bridge.surface (bridge core)

    /// The guard the kernel's host calls pass: the running turn's (its hands'), set before each action.
    /// The bindings the session's agent may use (T213), set at each turn from the hands: kernels started
    /// afterwards declare only those.
    member _.Allowed
        with get () = lock gate (fun () -> allowed)
        and set (value: string list option) = lock gate (fun () -> allowed <- value)

    member _.Guard
        with get () = lock gate (fun () -> guard)
        and set (value: HostCall -> Eff<'K, Result<Approval list, HostCallError>>) =
            lock gate (fun () -> guard <- value)

    /// A host call, from a cell or a direct tool: the guard, then the binding with the turn's settings.
    /// A command or a wait for a job of the running cell (`CellCommands`) runs for at most what is left
    /// of the cell's timeout, counted from after the guard, so a person's wait for a grant never counts.
    member _.Call
        (guard: HostCall -> Eff<'K, Result<Approval list, HostCallError>>)
        : HostCall -> Eff<'K, Result<Value, HostCallError>> =
        fun call ->
            eff {
                let cell, entered, order =
                    lock gate (fun () ->
                        match running with
                        | Some cell when call.CellId = Some cell.Id -> Some cell, Some(cell.Enter call), cell.Next()
                        | _ -> None, None, 0)

                // What the call did, in words for people (T205c), at its place in the cell's order.
                let act (result: Result<Value, HostCallError>) =
                    match cell, Activities.ofHostCall call result with
                    | Some cell, Some line -> lock gate (fun () -> cell.Act(order, line))
                    | _ -> ()

                let here = lock gate (fun () -> dir)
                let os = lock gate (fun () -> settings |> Option.map _.Os)

                // Paths as the workspace's, before the guards see them (T147).
                let call =
                    match os with
                    | Some os -> WorkingDir.rewrite os here call
                    | None -> call

                let! allowed = guard call

                // Answered; a call whose wait was cancelled stays guarded: it was stopped while it waited.
                match cell, entered with
                | Some cell, Some number -> lock gate (fun () -> cell.Answered number)
                | _ -> ()

                // The time left for the cell's commands, if this is one.
                let budget =
                    match cell with
                    | Some cell when List.contains call.Binding CellCommands.Bindings ->
                        cell.TimeoutMs
                        |> Option.map (fun timeoutMs ->
                            cell, timeoutMs, CellCommands.remaining timeoutMs (lock gate (fun () -> cell.Spent)))
                    | _ -> None

                match allowed, budget with
                | Error e, _ ->
                    act (Error e)
                    return Error e
                | Ok _, Some(_, timeoutMs, None) ->
                    act (Error(CellCommands.usedUp timeoutMs))
                    return Error(CellCommands.usedUp timeoutMs)
                | Ok approvals, _ ->
                    let call =
                        match budget with
                        | Some(_, _, Some left) -> CellCommands.bound left call
                        | _ -> call

                    let! journaled = watch.Calling call approvals

                    // A journaled command reports its process and output as it runs (T205d), so a
                    // host that stops meanwhile leaves the decision about it its partial output.
                    let available =
                        let core = current ()
                        let all = bindings core

                        match journaled with
                        | Some token when call.Binding = "shell.run" ->
                            let progress: CoreBindings.CommandProgress<'K> =
                                {
                                    Spawned = fun pid -> watch.Progress token (Some pid) ""
                                    Printed = fun text -> watch.Progress token None text
                                }

                            all
                            |> List.map (fun binding ->
                                if binding.Decl.Path = "shell.run" then
                                    CoreBindings.shellRunWith core (Some progress)
                                else
                                    binding)
                        | _ -> all

                    let dispatch = HostBinding.dispatch available call

                    let! result =
                        match budget with
                        | Some(cell, _, _) ->
                            eff {
                                let! result, took = Clock.timed dispatch
                                lock gate (fun () -> cell.Spent <- cell.Spent + took)
                                return result
                            }
                        | None -> dispatch

                    match journaled with
                    | Some index -> do! watch.Called index result
                    | None -> ()

                    record call result
                    act result

                    let shown =
                        match os with
                        | Some os -> WorkingDir.present os here call.Binding result
                        | None -> result

                    returned call here shown
                    return shown
            }

    /// The live kernel, or a new one (`Restarted` when an earlier one died, here or before the host
    /// restarted: then at most `restore` kept values come back as `Out[cell]`). How the kernel before
    /// it ended is journaled before the launch, and launches before they start, so their numbers (and
    /// owned directories) are never reused. Runs in the hands' environment, so the kernel lives in its
    /// scope rather than the turn's.
    member this.Acquire
        (hands: Hands<'K>, limits: KernelLimits, restore: int)
        : Eff<'K, Result<Kernel * KernelNote, string>> =
        eff {
            let alive =
                lock gate (fun () ->
                    match kernel with
                    | Some(k, _) when not (Kernel.exited k).IsCompleted -> Some k
                    | _ -> None)

            match alive with
            | Some k -> return Ok(k, KernelNote.Same)
            | None ->
                let! known, knownEnd =
                    match lock gate (fun () -> launches) with
                    | Some last -> Eff.ret (last, None)
                    | None -> journal.LastLaunch

                let previous, last, launch, here, endedHere =
                    lock gate (fun () ->
                        let previous = kernel
                        // Whether an earlier kernel of this session started in this process.
                        let here = launches |> Option.exists (fun last -> last > 0)
                        let last = launches |> Option.defaultValue known
                        let endedHere = ended
                        kernel <- None
                        ended <- None
                        launches <- Some(last + 1)
                        dropped <- dir
                        dir <- WorkingDir.Workspace
                        previous, last, last + 1, here, endedHere)

                // How the kernel before this one ended, journaled before this launch (T135): it died
                // since its last cell, a cell already found it gone (journaled then), or the host
                // stopped while it ran.
                let! before =
                    match previous with
                    | Some(dead, _) ->
                        eff {
                            let! code = Eff.shield (Kernel.close dead)
                            let how = KernelEnd.Exited(code, KernelEnds.stderrTail (Kernel.stderr dead))
                            do! Eff.shield (journal.Ended { Launch = last; How = how })
                            return Some how
                        }
                    | None when here -> Eff.ret endedHere
                    | None when last > 0 ->
                        match knownEnd with
                        | Some how -> Eff.ret (Some how)
                        | None ->
                            eff {
                                let how = KernelEnd.HostStopped
                                do! Eff.shield (journal.Ended { Launch = last; How = how })
                                return Some how
                            }
                    | None -> Eff.ret None

                let why =
                    before
                    |> Option.map (KernelEnds.describe hands.Os)
                    |> Option.defaultValue "stopped"

                let core = current ()
                let bridge = bridge core

                match Bridge.validate bridge with
                | _ :: _ as issues -> return Error("invalid bridge:\n" + Issue.renderAtMost 10 issues)
                | [] ->
                    let host: KernelHost<'K> =
                        {
                            HostCall =
                                this.Call(fun call ->
                                    let current = this.Guard
                                    current call)
                            Finish = finishing.Validate
                            Output = watch.Output
                            Activity =
                                fun notice ->
                                    // What the kernel reported (T205c): a line, and the files a `read`
                                    // names become the cell's sources. Reports after the cell ended
                                    // belong to no receipt.
                                    lock gate (fun () ->
                                        match running with
                                        | Some cell when not notice.Late && notice.CellId = Some cell.Id ->
                                            cell.Act(cell.Next(), Activities.ofKernel notice.Activity)

                                            for path in Activities.readPaths notice.Activity do
                                                cell.Reads <- Reads.add path cell.Reads
                                        | _ -> ())

                                    Eff.unit
                        }

                    let start: StartKernel<'K> =
                        {
                            Host = host
                            Setup = Bridge.setup bridge limits (Some hands.Workspace)
                            Surface = Bridge.surface bridge
                            Launch = launch
                        }

                    do! journal.Launching launch

                    match! hands.Interpreter.Start start with
                    | Error e ->
                        let how = KernelEnd.NotStarted e
                        lock gate (fun () -> ended <- Some how)
                        do! Eff.shield (journal.Ended { Launch = launch; How = how })
                        return Error e
                    | Ok started ->
                        lock gate (fun () -> kernel <- Some(started, launch))

                        if launch > 1 then
                            let! restored = journal.Restore restore started
                            return Ok(started, KernelNote.Restarted(launch, why, restored))
                        else
                            return Ok(started, KernelNote.Same)
        }

    /// Runs a cell, shielded from the turn: if the turn is cancelled (an interrupt) while the cell
    /// runs, the cell is stopped in stages (`Kernel.interrupt`: cancel, then kill), and the cancellation
    /// goes on. A kernel that exited or was killed is dropped; the next cell starts a new one.
    member _.Run(k: Kernel, cell: CellRun, turn: CancellationToken) : Eff<'K, CellRecord> =
        eff {
            let state = RunningCell(cell.CellId, cell.TimeoutMs)
            lock gate (fun () -> running <- Some state)

            // `true` once the turn was cancelled while the cell ran, `false` once the cell answered.
            let cancelled =
                TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

            let answer: Eff<'K, Result<CellResult, KernelFailure>> =
                eff {
                    try
                        let! result = Kernel.run k cell
                        return result
                    finally
                        cancelled.TrySetResult false |> ignore
                }

            let decided: Eff<'K, bool> =
                fun env ->
                    task {
                        use _ = turn.Register(fun () -> cancelled.TrySetResult true |> ignore)

                        use _ =
                            env.Scope.Cancellation.Register(fun () -> cancelled.TrySetCanceled() |> ignore)

                        return! cancelled.Task
                    }

            let interrupt: Eff<'K, Interruption option> =
                eff {
                    match! decided with
                    | true ->
                        let! how = Kernel.interrupt k
                        return Some how
                    | false -> return None
                }

            try
                // Not a race: an interrupt that began ends on its own (the cell stopped, or the kernel
                // was killed), also when the cell's answer comes first. Cut short, its `cell/cancel`
                // would be cancelled at the kernel (`$/cancelRequest`) or not depending on whether the
                // kernel's answer to it was handled yet: timing, which replay cannot take again.
                let! answered, how = Eff.shield (Eff.both answer interrupt)

                // A killed kernel is closed here: deciding it from what was done rather than from
                // whether its connection has ended yet keeps it deterministic (replay).
                let exited =
                    match answered, how with
                    | Error(KernelFailure.Exited _), _
                    | _, Some Interruption.Killed -> true
                    | _ -> (Kernel.exited k).IsCompleted

                let! ended' =
                    if exited then
                        eff {
                            let launch =
                                lock gate (fun () ->
                                    match kernel with
                                    | Some(current, launch) when obj.ReferenceEquals(current, k) ->
                                        kernel <- None
                                        Some launch
                                    | _ -> None)

                            let! code = Eff.shield (Kernel.close k)

                            let how =
                                match how with
                                | Some Interruption.Killed -> KernelEnd.Killed
                                | _ -> KernelEnd.Exited(code, KernelEnds.stderrTail (Kernel.stderr k))

                            // Journaled now, while the host knows how (T135); the next launch says why.
                            match launch with
                            | Some launch ->
                                lock gate (fun () -> ended <- Some how)
                                do! Eff.shield (journal.Ended { Launch = launch; How = how })
                            | None -> ()

                            return Some how
                        }
                    else
                        Eff.ret None

                if how.IsSome || turn.IsCancellationRequested then
                    return raise (OperationCanceledException turn)
                else
                    return
                        lock gate (fun () ->
                            {
                                Result = answered
                                Finished = state.Finished
                                Reads = state.Reads
                                Activity =
                                    state.Activity
                                    |> List.sortBy fst
                                    |> List.map snd
                                    |> List.truncate Receipt.MaxActivity
                                Returned = state.Returned
                                Ended = ended'
                                Waiting = state.Guarded |> List.map snd
                            })
            finally
                lock gate (fun () -> running <- None)
        }

    /// Shuts the kernel down (the host stops).
    member _.Close() : Eff<'K, unit> =
        eff {
            let current =
                lock gate (fun () ->
                    let current = kernel
                    kernel <- None
                    current)

            match current with
            | Some(k, _) -> do! Eff.shield (Kernel.close k |> Eff.ignore)
            | None -> ()
        }

    override _.ToString() = $"kernel of {session}"
