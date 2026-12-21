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
        /// The decision ledger (T301e: `lem.ledger`), as the host gives it to sessions; a recording journals
        /// what it answered, as for agents (`LedgerHands.none`: no ledger, no `ledger` bindings).
        Ledger: LedgerHands<'K>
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
        | TurnResult.Waiting(ids, _, _) ->
            ids
            |> List.indexed
            |> List.choose (fun (i, id) ->
                check id
                |> Option.map (fun reason -> at [ PathSegment.Key "jobs"; PathSegment.Index i ] reason))
        | _ -> []

    /// `waiting` names runs the session watches (T304k): runs a cell of it stopped waiting for that have
    /// not ended (the session's `WatchedRuns`, which a run's end notice clears).
    let runs (state: SessionState) (result: TurnResult) : Issue list =
        match result with
        | TurnResult.Waiting(_, ids, _) ->
            ids
            |> List.indexed
            |> List.filter (fun (_, id) -> not (List.contains id state.WatchedRuns))
            |> List.map (fun (i, id) ->
                at
                    [ PathSegment.Key "runs"; PathSegment.Index i ]
                    $"{Json.quote id} is not a run this session waits for: wait only for runs a cell stopped waiting for that still go on (its receipt names them); a run that ended already was told as a message")
        | _ -> []

    /// `waiting` waits for something: a job or a run.
    let waiting (result: TurnResult) : Issue list =
        match result with
        | TurnResult.Waiting([], [], _) ->
            [
                at [ PathSegment.Key "jobs" ] "a waiting result names the jobs or runs it waits for"
            ]
        | _ -> []

    /// Every check for a turn.
    let all
        (policy: EvidencePolicy)
        (state: SessionState)
        (check: string -> string option)
        : (TurnResult -> Issue list) list =
        [ summary; evidence policy; requests state; waiting; jobs check; runs state ]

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
        /// The cell's wall time (T304k), in milliseconds, when it ran out and the host stopped the cell.
        WallOut: int option
        /// Whether host calls of the cell took some of its wall time before it ran out (T304k), rather
        /// than its own work alone: decided from what the wall clock journaled (`CellWall`).
        WallInCalls: bool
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

/// A cell's wall time (T304k): its elapsed time, host calls included, which kernels do not count
/// (`timeoutMs` is the cell's own time). The host stops a cell whose wall time runs out as an interrupt
/// does (`Kernel.interrupt`). Time a person is asked does not count: on the hands' clock (journaled), the
/// host waits for one delay to the deadline, which a call of the cell entering the guard cancels; once no
/// call is in the guard, it waits again for what is left. A stretch in the guard counts unless it lasted a
/// slice or more (a person was asked for a grant or an approval). A cell waiting on a run journals one
/// delay. Only waits in the cell's own guard pause it: requests that the runs it waits for open (a
/// workflow's gate, an agent's grant) do not. Pure.
[<RequireQualifiedAccess>]
module CellWall =
    /// How long a stretch in the guard lasts at least for a person to have been asked: it does not count.
    [<Literal>]
    let SliceMs = 5000

    /// How long past its wall time a cell may still answer on its own before the host interrupts it:
    /// its own timeout can run out at the same time (no host calls, or both capped by the turn's
    /// time budget), and whether the host interrupts then must not depend on which it saw first.
    [<Literal>]
    let GraceMs = 1000

    /// A cell's `timeoutMs` argument within the cap (`codeact.cell.maxTimeoutMs`).
    let asked (cap: int) (asked: int option) : int option =
        asked |> Option.map (fun ms -> max 1 (min ms cap))

    /// How long a cell may run in all: its `timeoutMs` argument (capped, `asked`), else the slot
    /// (`codeact.cell.wallMs`), within what is left of the turn's time (`TimeBudget.cellTimeoutMs`).
    let ms (slot: int) (asked: int option) (left: TimeSpan option) : int =
        TimeBudget.cellTimeoutMs (defaultArg asked slot) left

    /// The cell's own time (`timeoutMs` sent to the kernel): the slot (`codeact.cell.timeoutMs`), raised to
    /// the cell's `timeoutMs` argument when that is larger, within what is left of the turn's time.
    let ownMs (slot: int) (asked: int option) (left: TimeSpan option) : int =
        TimeBudget.cellTimeoutMs (max slot (defaultArg asked 0)) left

    /// What the receipt of a cell its wall time stopped says: the time, and the runs its host calls
    /// started that go on (`id (kind label)`), of which the session is told when each ends (with
    /// `toldHere` false, the session an agent's session acts for is). `inCalls`: whether host calls of
    /// the cell took some of its time; otherwise its own work ran out of it.
    let stopped (wallMs: int) (inCalls: bool) (runs: string list) (toldHere: bool) : string =
        let time = TimeBudget.describe (TimeSpan.FromMilliseconds(float wallMs))

        let why =
            if inCalls then
                $"The cell's wall time ({time}) ran out, its host calls included: it was stopped."
            else
                $"The cell's wall time ({time}) ran out: it was stopped."

        match runs with
        | [] when inCalls ->
            $"[{why} Its own time does not count host calls; the wall time does. Pass a larger timeoutMs to the cell, or work in smaller cells.]"
        | [] -> $"[{why} Pass a larger timeoutMs to the cell, or work in smaller cells.]"
        | runs when not toldHere ->
            let named = String.concat ", " runs
            $"[{why} These runs still go on: {named}; the session you act for is told when each ends.]"
        | runs ->
            let named = String.concat ", " runs

            $"[{why} These runs still go on: {named}; you will be told when each ends, as a message. To wait for them, finish with {{ kind: \"waiting\", runs: [...], note }}.]"

/// How a running cell stops (`SessionKernel.Run`): it answered, the turn was cancelled (an interrupt),
/// or its wall time ran out (T304k).
[<RequireQualifiedAccess>]
type internal CellStop =
    | Answered
    | Interrupted
    | WallOut

/// The cell running in a session's kernel: what its host calls and `finish` are attributed to.
type private RunningCell(id: string, timeoutMs: int option) =
    let mutable entered = 0
    // Completes when its host call of that number leaves the guard (the wall clock's pauses, T304k).
    let departures = System.Collections.Generic.Dictionary<int, TaskCompletionSource>()

    member val Id = id
    /// The cell's `timeoutMs`, which its commands and waits share.
    member val TimeoutMs = timeoutMs
    member val Reads = Reads.none with get, set
    member val Returned: Returned list = [] with get, set
    member val Finished: TurnResult option = None with get, set
    /// How long its commands and waits ran.
    member val Spent = TimeSpan.Zero with get, set
    /// How many of its host calls run now, in the guard or after it (T304k).
    member val Calls = 0 with get, set
    /// Its host calls in the guard: numbered as they enter.
    member val Guarded: (int * HostCall) list = [] with get, set

    /// The wall clock's delay to its deadline while it runs: cancelled when a call enters the guard.
    member val Waking: CancellationTokenSource option = None with get, set

    /// Calls that entered the guard while no delay was armed: each cancels one of the next delays at
    /// once (`Arm`), so the wall clock waits once per entry, whether the call came before or after the
    /// delay was armed (timing, which replay cannot take again).
    member val Pending = 0 with get, set

    /// Whether the cell's answer is in (`Close`): calls that enter the guard after it no longer
    /// concern the wall clock.
    member val Closed = false with get, set

    /// The wall clock's next delay: its cancellation, which a call entering the guard cancels
    /// (`TakeWaking`); already cancelled for a call that entered while none was armed.
    member this.Arm() : CancellationTokenSource =
        let waking = new CancellationTokenSource()

        if this.Pending > 0 then
            this.Pending <- this.Pending - 1
            waking.Cancel()
        else
            this.Waking <- Some waking

        waking

    /// The wall clock's delay, for a call that enters the guard to cancel (outside the lock); none
    /// armed, the next one is (`Pending`). None once the cell's answer is in.
    member this.TakeWaking() : CancellationTokenSource option =
        if this.Closed then
            None
        else
            let waking = this.Waking
            this.Waking <- None

            if waking.IsNone then
                this.Pending <- this.Pending + 1

            waking

    /// The cell's answer is in: the calls that entered the guard before it are all the wall clock
    /// waits for (a call the cell awaits enters before its answer).
    member this.Close() = this.Closed <- true

    /// Completes when its host call of that number left the guard: at once if it did.
    member this.Departed(number: int) : Task =
        match departures.TryGetValue number with
        | true, departure -> departure.Task
        | _ -> Task.CompletedTask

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
        departures[entered] <- TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        entered

    /// The guard answered the call.
    member this.Answered(number: int) =
        this.Guarded <- this.Guarded |> List.filter (fun (n, _) -> n <> number)

        match departures.TryGetValue number with
        | true, departure -> departure.TrySetResult() |> ignore
        | _ -> ()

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

    /// Why the running cell cannot end its turn waiting for a request now (`lem.ledger.ask`, T301e): no
    /// cell runs (`notInCell`), or it called `finish` (`finished`); `None` when it can. Checked before
    /// anything opens.
    member _.AskRefusal() : (string * string) option =
        lock gate (fun () ->
            match running with
            | None -> Some("notInCell", "ledger.ask ends the turn: call it from the running cell")
            | Some cell ->
                match cell.Finished with
                | None
                | Some(TurnResult.NeedInput _) -> None
                | Some _ ->
                    Some(
                        "finished",
                        "this cell called finish already: ledger.ask ends the turn waiting for an answer, so ask in a cell without finish"
                    ))

    /// Ends the running cell's turn waiting for a request (`lem.ledger.ask`, T301e): `NeedInput` with it,
    /// after what earlier asks of the cell named. A cell that called `finish` keeps its result (false), as
    /// a `finish` after the ask replaces it. False when no cell runs.
    member _.Await(request: string) : bool =
        lock gate (fun () ->
            match running with
            | Some cell ->
                match cell.Finished with
                | Some(TurnResult.NeedInput requests) when List.contains request requests -> true
                | Some(TurnResult.NeedInput requests) ->
                    cell.Finished <- Some(TurnResult.NeedInput(requests @ [ request ]))
                    true
                | None ->
                    cell.Finished <- Some(TurnResult.NeedInput [ request ])
                    true
                | Some _ -> false
            | None -> false)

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
                let cell, entered, order, waking =
                    lock gate (fun () ->
                        match running with
                        | Some cell when call.CellId = Some cell.Id ->
                            cell.Calls <- cell.Calls + 1
                            Some cell, Some(cell.Enter call), cell.Next(), cell.TakeWaking()
                        | _ -> None, None, 0, None)

                // The wall clock stops counting while the call is in the guard (T304k).
                waking |> Option.iter (fun waking -> waking.Cancel())

                try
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
                finally
                    match cell with
                    | Some cell -> lock gate (fun () -> cell.Calls <- cell.Calls - 1)
                    | None -> ()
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
    /// goes on. A kernel that exited or was killed is dropped; the next cell starts a new one. With a
    /// wall time (`wallMs`, T304k), the cell is stopped the same way once it has run that long, host
    /// calls included (`CellWall`), and its record says so: its outcome is a timeout.
    member _.Run(k: Kernel, cell: CellRun, wallMs: int option, turn: CancellationToken) : Eff<'K, CellRecord> =
        eff {
            let state = RunningCell(cell.CellId, cell.TimeoutMs)
            lock gate (fun () -> running <- Some state)

            // How the cell stops: the turn was cancelled while it ran, its wall time ran out, or it
            // answered.
            let cancelled =
                TaskCompletionSource<CellStop>(TaskCreationOptions.RunContinuationsAsynchronously)

            // Cancelled once the cell's answer is in (the wall clock's end).
            use answerIn = new CancellationTokenSource()

            // Completes once the wall clock read its start and asked for its first delay (T304k): the
            // cell is sent only then, so its wall time counts from before the kernel sees it. Otherwise a
            // call of the cell could enter the guard before the wall clock's first round, and the time it
            // spent there before that round read the clock would not count (T156f). When the session is
            // recorded, the delay may be armed only after the send (`Record.clock` can flush the journal
            // first): the time still counts from `started`, and a call that enters the guard meanwhile
            // cancels the delay through `waking`. Completed inline: nothing more is journaled.
            let wallStarted = TaskCompletionSource<unit>()

            // Completes once the cell was sent (`Kernel.run` noted it as running), or its answer is in:
            // an interrupt decided before (a turn cancelled as the cell starts) stops it once it runs.
            // Its continuations run inline: `interrupt` (its `cell/cancel` too) goes on inside `answer`'s
            // flow, where no lock is held.
            let sent = TaskCompletionSource<unit>()

            let answer: Eff<'K, Result<CellResult, KernelFailure>> =
                eff {
                    try
                        do! fun (_: 'K) -> wallStarted.Task

                        let! result =
                            fun (env: 'K) ->
                                let running = Kernel.run k cell env
                                sent.TrySetResult() |> ignore
                                running

                        return result
                    finally
                        sent.TrySetResult() |> ignore
                        cancelled.TrySetResult CellStop.Answered |> ignore
                        lock gate (fun () -> state.Close())
                        answerIn.Cancel()
                }

            let decided: Eff<'K, CellStop> =
                fun env ->
                    task {
                        use _ =
                            turn.Register(fun () -> cancelled.TrySetResult CellStop.Interrupted |> ignore)

                        use _ =
                            env.Scope.Cancellation.Register(fun () -> cancelled.TrySetCanceled() |> ignore)

                        return! cancelled.Task
                    }

            // The wall clock (T304k), on the hands' clock (journaled): a delay to the deadline, cancelled
            // when a call of the cell enters the guard, so replay cancels it where the recording did, and
            // armed again with what is left once that call left the guard. A stretch in the guard counts
            // unless it lasted a slice or more (a person was asked). What it journals is a function of
            // journaled facts only, never of which flow got somewhere first:
            // - one round per call that entered the guard before the cell's answer (a call the cell
            //   awaits enters before it), each waiting for that call to leave the guard (not for the
            //   guard to be empty, which depends on when the next call came), and a last one;
            // - it runs until the cell's answer is in, not until the cell is stopped: an interrupt (the
            //   turn's, or its own) does not decide how far it got. Once the answer is in, the rounds left
            //   run without waiting, and the last delay is cancelled;
            // - it stops when its delay fires (a journaled outcome replay keeps), also when rounds used
            //   up its time (then its delay is one of nothing), and the cell has not answered within a
            //   grace (`GraceMs`, journaled too): its own timeout may run out at the same time.
            // Whether host calls of the cell took some of its time when it ran out (its rounds: not which
            // calls happened to be running then, which replay cannot take again):
            let mutable inCalls = false

            // Waits until call `number` left the guard (or the cell's answer is in): the time of it
            // that counts. Two readings either way.
            let departed (number: int) : Eff<'K, TimeSpan> =
                eff {
                    let! entered = Clock.monotonic

                    do!
                        fun (_: 'K) ->
                            task {
                                let out = lock gate (fun () -> state.Departed number)

                                try
                                    do! out.WaitAsync(answerIn.Token)
                                with :? OperationCanceledException ->
                                    ()
                            }

                    let! left = Clock.monotonic
                    let stretch = left - entered

                    return
                        if stretch < TimeSpan.FromMilliseconds(float CellWall.SliceMs) then
                            stretch
                        else
                            TimeSpan.Zero
                }

            // One round per call that entered the guard, and a last one: each round reads the clock and
            // waits for its delay; cancelled by a call, it reads the clock again and waits for that call
            // to leave the guard. Calls enter in the order the rounds take them (`Arm`, `TakeWaking`).
            let deadline (ms: int) : Eff<'K, unit> =
                eff {
                    let mutable left = TimeSpan.FromMilliseconds(float ms)
                    let mutable fired = false
                    let mutable over = false
                    let mutable round = 0

                    while not over do
                        // Cancelled at once for a call that entered the guard while none was armed.
                        let waking = lock gate (fun () -> state.Arm())

                        let linked =
                            CancellationTokenSource.CreateLinkedTokenSource(answerIn.Token, waking.Token)

                        try
                            let! started = Clock.monotonic

                            let sleep =
                                Eff.catch (
                                    Eff.withScope
                                        (fun scope ->
                                            { scope with
                                                Cancellation = linked.Token
                                            })
                                        (Clock.sleep (max left TimeSpan.Zero))
                                )

                            // The cell is sent once the wall clock asked for its first delay (`wallStarted`).
                            let! slept =
                                fun (env: 'K) ->
                                    let sleeping = sleep env
                                    wallStarted.TrySetResult() |> ignore
                                    sleeping

                            // A call took this delay (or it was cancelled for one at once): none can
                            // once the answer is in (`TakeWaking`).
                            let byCall =
                                lock gate (fun () ->
                                    match state.Waking with
                                    | Some current -> not (obj.ReferenceEquals(current, waking))
                                    | None -> true)

                            match slept with
                            | Ok() ->
                                over <- true

                                // A grace for the cell's own answer (`GraceMs`), also journaled.
                                let! graced =
                                    Eff.catch (
                                        Eff.withScope
                                            (fun scope ->
                                                { scope with
                                                    Cancellation = answerIn.Token
                                                })
                                            (Clock.sleep (TimeSpan.FromMilliseconds(float CellWall.GraceMs)))
                                    )

                                match graced with
                                | Ok() -> fired <- true
                                | Error(:? OperationCanceledException) -> ()
                                | Error e -> Runtime.ExceptionServices.ExceptionDispatchInfo.Throw e
                            | Error(:? OperationCanceledException) when byCall ->
                                round <- round + 1
                                let! entered = Clock.monotonic
                                left <- left - (entered - started)
                                let! counted = departed round
                                left <- left - counted
                            | Error(:? OperationCanceledException) -> over <- true
                            | Error e -> Runtime.ExceptionServices.ExceptionDispatchInfo.Throw e
                        finally
                            lock gate (fun () ->
                                match state.Waking with
                                | Some current when obj.ReferenceEquals(current, waking) -> state.Waking <- None
                                | _ -> ())

                            // `waking` is not disposed: a call that took it may still cancel it.
                            linked.Dispose()

                    // Ran out: its delay fired (with nothing left, a delay of nothing: also journaled).
                    if fired then
                        inCalls <- round > 0
                        cancelled.TrySetResult CellStop.WallOut |> ignore
                }

            let wall: Eff<'K, unit> =
                eff {
                    try
                        match wallMs with
                        | Some ms -> return! deadline ms
                        | None -> ()
                    finally
                        wallStarted.TrySetResult() |> ignore
                }

            let interrupt: Eff<'K, (CellStop * Interruption) option> =
                eff {
                    let! stop = decided

                    match stop with
                    | CellStop.Answered -> return None
                    | stop ->
                        do! fun (_: 'K) -> sent.Task
                        let! how = Kernel.interrupt k
                        return Some(stop, how)
                }

            try
                // Not a race: an interrupt that began ends on its own (the cell stopped, or the kernel
                // was killed), also when the cell's answer comes first. Cut short, its `cell/cancel`
                // would be cancelled at the kernel (`$/cancelRequest`) or not depending on whether the
                // kernel's answer to it was handled yet: timing, which replay cannot take again.
                let! answered, (stopped, ()) = Eff.shield (Eff.both answer (Eff.both interrupt wall))
                let how = stopped |> Option.map snd

                // Stopped at its wall time (T304k), unless it had ended on its own meanwhile.
                let wallOut =
                    match stopped, answered with
                    | Some(CellStop.WallOut, _), Ok { Outcome = CellOutcome.Cancelled }
                    | Some(CellStop.WallOut, _), Error _ -> wallMs
                    | _ -> None

                let answered =
                    match wallOut, answered with
                    | Some ms, Ok({ Outcome = CellOutcome.Cancelled } as result) ->
                        Ok
                            { result with
                                Outcome = CellOutcome.TimedOut ms
                            }
                    | _ -> answered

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

                let interrupted =
                    match stopped with
                    | Some(CellStop.Interrupted, _) -> true
                    | _ -> false

                if interrupted || turn.IsCancellationRequested then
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
                                WallOut = wallOut
                                WallInCalls = wallOut.IsSome && inCalls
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
