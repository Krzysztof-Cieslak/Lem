/// The CodeAct strategy (T127, docs/modules/codeact.md) under Native AOT: a session on the session host
/// whose turns the strategy runs, with a scripted model, the script kernel in process, and the
/// workspace in memory. A hybrid turn reads, edits, runs a command, runs cells and finishes with
/// evidence; a cells-only turn replies in text twice and ends asking the user. The output is the turns'
/// endings, the requests' tools, the receipts, the context log, and the replay of the logs into the
/// requests sent.
module Lem.Aot.Scenarios.CodeAct

open System
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Lem
open Lem.Aot.Scenarios.Show
open Lem.Contracts
open Lem.Effects
open Lem.Effects.Fakes
open Lem.Effects.Live
open Lem.Envd
open Lem.Machines
open Lem.Machines.Host
open Lem.Models
open Lem.Rpc
open Lem.Store
open Lem.Store.Fakes
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Kernel
open Lem.Prompt
open Lem.Sdk
open Lem.Variants.Fakes
open Lem.Models.Fakes
open Lem.CodeAct

/// JSON without process ids: fake commands number their processes for the whole process, so a scenario
/// that runs again (or beside others) would print others (T205d's command reports carry them).
let private withoutPids (json: string) : string =
    System.Text.RegularExpressions.Regex.Replace(json, "\"pid\":[0-9]+", "\"pid\":0")


type private HostEnv =
    {
        Clock: Clock
        Trace: Trace
        Llm: Llm
        Scope: Scope
    }

    interface IClock with
        member env.Clock = env.Clock

    interface ITrace with
        member env.Trace = env.Trace

    interface ILlm with
        member env.Llm = env.Llm

    interface IScopeWith<HostEnv> with
        member env.Scope = env.Scope
        member env.WithScope scope = { env with Scope = scope }

    override _.ToString() = "HostEnv"

type private HandsEnv =
    {
        Clock: Clock
        FsRead: FsRead
        Fs: Fs
        FsOps: FsOps
        Shell: Shell
        Scope: Scope
    }

    interface IClock with
        member env.Clock = env.Clock

    interface IFs with
        member env.FsRead = env.FsRead
        member env.Fs = env.Fs

    interface IFsOps with
        member env.FsOps = env.FsOps

    interface IShell with
        member env.Shell = env.Shell

    /// Where output cut by the bindings goes (T201a): one store for every environment of this type.
    static member val Stored = Lem.Store.Fakes.InMemoryBlobs()

    interface Lem.Store.IBlobs with
        member _.Blobs = HandsEnv.Stored.Blobs

    /// Ids of handles (T201b): seeded, the same in every run.
    static member val SeededIds = Lem.Effects.Fakes.FakeIds(7UL, Lem.Effects.Fakes.FakeClock(Instant.unixEpoch).Clock)

    interface IIds with
        member _.Ids = HandsEnv.SeededIds.Ids

    interface IScopeWith<HandsEnv> with
        member env.Scope = env.Scope
        member env.WithScope scope = { env with Scope = scope }

    override _.ToString() = "HandsEnv"

let private os =
    if OperatingSystem.IsWindows() then Os.Windows
    elif OperatingSystem.IsMacOS() then Os.MacOs
    else Os.Linux

let private workspace = if OperatingSystem.IsWindows() then @"C:\work" else "/work"

/// The script kernel in this process: a fresh one for each launch.
let private kernel: Interpreter<HandsEnv> =
    {
        Language = "script"
        Prompt =
            fun _ surface ->
                "Cells are scripts. Bindings: "
                + String.concat ", " (surface.Bindings |> List.map (fun b -> b.Path))
        Start =
            fun start ->
                fun env ->
                    task {
                        let script = Kernel.ScriptKernel.Kernel ignore
                        let frames = ConnectionLimits.frames KernelOptions.defaults.Limits
                        let client, server = InProcess.pair (1 <<< 20) frames frames

                        let serverEnv: Rpc.TestService.Env =
                            {
                                Clock = SystemClock.clock
                                Scope = Scope.root
                            }

                        Eff.run serverEnv (Rpc.accept script.Service server) |> ignore

                        let terminate () =
                            server.Abort()
                            script.Kill()
                            Task.FromResult()

                        match!
                            Eff.run env (Kernel.connect KernelOptions.defaults start.Host start.Setup terminate client)
                        with
                        | Ok k -> return Ok k
                        | Error e -> return Error(string e)
                    }
        Launches = None
    }

let private call (n: int) (name: string) (arguments: (string * Json) list) : ChatEvent list =
    ChatEvents.ofResponse
        {
            Id = None
            Model = Some "model"
            Parts =
                [
                    Part.ToolCall
                        {
                            Id = $"call-{n}"
                            Name = name
                            Arguments = Json.serialize (Json.Object arguments)
                            State = None
                        }
                ]
            Stop = StopReason.ToolUse
            Usage =
                { Usage.zero with
                    Input = 100
                    Output = 10
                }
        }

let private text (words: string) : ChatEvent list =
    ChatEvents.ofResponse
        {
            Id = None
            Model = Some "model"
            Parts = [ Part.text words ]
            Stop = StopReason.EndTurn
            Usage =
                { Usage.zero with
                    Input = 100
                    Output = 10
                }
        }

let private cell (n: int) (code: string) =
    call n "cell" [ "code", Json.String code ]

/// A reply from a request the provider counted `input` tokens of.
let private sized (input: int) (events: ChatEvent list) : ChatEvent list =
    events
    |> List.map (fun event ->
        match event with
        | ChatEvent.UsageUpdated usage -> ChatEvent.UsageUpdated { usage with Input = input }
        | other -> other)

/// Whether a request asked for a summary (compaction) rather than the turn's next step.
let private isSummary (request: ChatRequest) : bool =
    match request.Messages |> List.tryLast |> Option.bind (fun m -> List.tryLast m.Parts) with
    | Some(Part.Text text) -> text.Text.StartsWith("[Compaction:", StringComparison.Ordinal)
    | _ -> false

let private hash (request: ChatRequest) =
    let json = Json.serializeCanonical (ChatRequest.codec.Encode request)
    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes json)).Substring(0, 16)

let private within (task: Task<'T>) =
    task.WaitAsync(TimeSpan.FromSeconds 60.0)

/// Runs one session's turn with these replies, selections and the models' catalog; gives the output
/// lines.
let private sessionIn
    (catalog: ModelRef -> ModelInfo option)
    (name: string)
    (selections: (string * Json) list)
    (replies: ChatEvent list list)
    : Task<string list> =
    task {
        let lines = ResizeArray<string>()
        let fsClock = FakeClock(Instant.ofUnixMicroseconds 1_700_000_000_000_000L)

        let fs =
            InMemoryFs(fsClock.Clock, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())

        fs.AddDirectory workspace

        fs.AddText(
            (if OperatingSystem.IsWindows() then
                 @"C:\work\notes.md"
             else
                 "/work/notes.md"),
            "# Notes\nfirst\n"
        )

        let shell =
            ScriptedShell(fun command ->
                match command.Spec.Program with
                | Program.Script script -> Some(Ok(ScriptedShell.output 0 $"ran {script}\n" ""))
                | Exec(file, _) -> Some(Error(NotStarted(file, "not scripted"))))

        let queue = Collections.Generic.Queue<ChatEvent list>(replies)

        let script =
            ScriptedLlm(fun _ -> lock queue (fun () -> if queue.Count > 0 then Some(queue.Dequeue()) else None))

        let env: HostEnv =
            {
                Clock = SystemClock.clock
                Trace = Trace.none
                Llm = script.Llm
                Scope = Scope.root
            }

        let hands: HandsEnv =
            {
                Clock = SystemClock.clock
                FsRead = fs.FsRead
                Fs = fs.Fs
                FsOps = FsOpsOver.create fs.FsRead fs.Fs
                Shell = shell.Shell
                Scope = Scope.root
            }

        let variants =
            FakeVariants.create CodeActSlots.read (("model.role.main", Json.String "test/model") :: selections)

        let store = InMemoryEventLog<Payload>()
        let sessions = SessionLog.typed store.Log
        let contexts = ContextLog.typed store.Log

        let codeact =
            CodeAct.create
                {
                    Sessions = sessions
                    Contexts = contexts
                    Steps = StepJournal.typed store.Log
                    Blobs = None
                    Profile = fun _ -> Eff.ret variants
                    Hands =
                        fun _ ->
                            Eff.ret (
                                Ok
                                    {
                                        Env = hands
                                        Workspace = workspace
                                        Os = os
                                        CommandEnv = Inherit []
                                        Interpreter = kernel
                                        Guard = fun _ -> EffResult.ok []
                                        Snapshots = None
                                        BlobRoot = None
                                        Sandbox = None
                                        Variables = []
                                        Jobs = Jobs.none
                                        Agents = Agents.none
                                        Ledger = LedgerHands.none
                                    }
                            )
                    Catalog = catalog
                }

        let settings =
            { SessionSettings.defaults with
                Kinds = Questions.kinds
            }

        let! host =
            Eff.run env (SessionHost.create sessions (InMemorySnapshots()).Store codeact.Runner settings)

        let alice = Attribution.create "user:alice" "scenario"

        let! _ =
            Eff.run env (SessionHost.start host "s1" (IdempotencyKey "start") alice "p1" None)
            |> within

        let! _ =
            Eff.run
                env
                (SessionHost.send host "s1" (IdempotencyKey "p1") alice (Command.Prompt("Do it", PromptMode.Steer)))
            |> within

        let events () =
            store.Events(Session.stream "s1")
            |> List.map (EventLog.decode SessionLog.schema)

        let mutable ending = None
        let deadline = DateTime.UtcNow.AddSeconds 60.0

        while ending.IsNone && DateTime.UtcNow < deadline do
            ending <-
                events ()
                |> List.tryPick (fun r ->
                    match r.Event with
                    | Event.TurnEnded(1, ended, _) -> Some ended
                    | _ -> None)

            if ending.IsNone then
                do! Task.Delay 10

        let ended = ending |> Option.map string |> Option.defaultValue "did not end"

        lines.Add $"{name}: turn 1 {ended}"
        let all = script.Requests
        lines.Add $"requests: {all.Length}"

        // Summary requests (compaction): the request before each, and the instruction.
        for before, summary in List.pairwise all do
            if isSummary summary then
                let last = List.last summary.Messages

                let without =
                    { summary with
                        MaxOutputTokens = before.MaxOutputTokens
                        Messages =
                            (summary.Messages |> List.truncate (summary.Messages.Length - 1))
                            @ [
                                { last with
                                    Parts = last.Parts |> List.truncate (last.Parts.Length - 1)
                                }
                            ]
                    }

                lines.Add
                    $"summary request: {hash summary} is the call before it and the instruction: {hash without = hash before}"

        let requests = all |> List.filter (not << isSummary)

        lines.Add(
            "tools: "
            + (requests
               |> List.map (fun r -> r.Tools |> List.map (fun t -> t.Name) |> String.concat ",")
               |> List.distinct
               |> String.concat " | ")
        )

        let context =
            store.Events(ContextLog.stream "s1")
            |> List.map (EventLog.decode ContextLog.schema)

        for recorded in context do
            match recorded.Event with
            | ContextEvent.Returned receipt ->
                let shown = receipt.Pieces |> List.map Piece.render |> String.concat "\n"
                lines.Add(kv $"receipt {receipt.Step} {receipt.Name} error={receipt.IsError}" shown)
            | other -> lines.Add $"context {recorded.Seq}: {other}"

        // The logs replay into the requests sent.
        let! history = Eff.run env (ContextLog.load sessions contexts "s1") |> within

        let cfg =
            PromptSettings.config PromptSettings.defaults [] Exclusions.none ModelCaps.minimal.Caching

        let replies =
            history.Items
            |> List.indexed
            |> List.choose (fun (i, item) ->
                match item with
                | LogItem.Context(_, ContextEvent.Replied reply) -> Some(i, reply)
                | _ -> None)

        for (index, reply), sent in List.zip replies requests do
            let rendered =
                Render.render cfg (Transcript.ofItems (List.take index history.Items)) Live.none

            let replayed =
                Render.request
                    cfg
                    { sent with
                        System = []
                        Messages = []
                        Cache = { sent.Cache with Key = None }
                    }
                    { rendered with
                        Prompt =
                            { rendered.Prompt with
                                Suffix = reply.Shown
                            }
                    }

            lines.Add $"request {reply.Step}: {hash sent} replays: {hash replayed = hash sent}"

        let! state = Eff.run env (SessionHost.state host "s1") |> within

        for request in state.State.Requests do
            lines.Add(kv $"open {request.Request.Id} ({request.Request.Kind})" (Json.serialize request.Request.Payload))

        do! codeact.Close().WaitAsync(TimeSpan.FromSeconds 60.0)
        do! Eff.run env (SessionHost.stop host) |> within
        return List.ofSeq lines
    }

/// Runs one session's turn with these replies and selections, without a catalog.
let private session = sessionIn (fun _ -> None)

let private hybrid () : Task<string list> =
    session
        "hybrid"
        [ "agent.actionSurface", Json.String "hybrid" ]
        [
            call 1 "read" [ "path", Json.String "notes.md" ]
            call
                2
                "edit"
                [
                    "path", Json.String "notes.md"
                    "old", Json.String "first"
                    "new", Json.String "first\nsecond"
                ]
            call 3 "bash" [ "command", Json.String "make test" ]
            cell 4 "// intent: read it back\ncall n = fs.read [\"notes.md\"]\nn"
            cell
                5
                "// intent: finish\nfinish {\"kind\":\"done\",\"summary\":\"Added a line\",\"evidence\":[{\"kind\":\"command\",\"summary\":\"make test passed\"}]}"
        ]

let private textOnly () : Task<string list> =
    session "text-only" [] [ text "Which notes?"; text "Which notes should I change?" ]

/// Crash recovery (T128): a cell whose `deploy` hangs is in flight when the host process stops; a new
/// host recovers the turn, which pauses on a decision; restarting again opens nothing new; the answer
/// (`rerun`) runs the cell again and the turn goes on to finish; a later turn reads the value an
/// earlier cell returned back from the journal. The output is the decision card, the journal, the
/// receipts, the session's events and the replay of the logs into the requests sent.
let private recovery () : Task<string list> =
    task {
        let lines = ResizeArray<string>()
        let fsClock = FakeClock(Instant.ofUnixMicroseconds 1_700_000_000_000_000L)

        let fs =
            InMemoryFs(fsClock.Clock, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())

        fs.AddDirectory workspace

        let deploying =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let deploys = ref 0

        let run (command: Lem.Effects.Command) (token: CancellationToken) =
            task {
                let first =
                    lock deploying (fun () ->
                        deploys.Value <- deploys.Value + 1
                        deploys.Value = 1)

                if first then
                    deploying.TrySetResult() |> ignore
                    do! Task.Delay(Threading.Timeout.Infinite, token)

                let script =
                    match command.Spec.Program with
                    | Program.Script script -> script
                    | Exec(file, _) -> file

                return Ok(ScriptedShell.output 0 $"ran {script}\n" "")
            }

        // `shell.run` spawns its commands (T142): each is a process whose run its kill cancels.
        let shell: Shell =
            {
                Run = run
                Spawn = fun spec _ -> Task.FromResult(Ok(Lem.Aot.Scenarios.Kernel.ScriptProc.command run spec))
            }

        let queue =
            Collections.Generic.Queue<ChatEvent list>(
                [
                    cell
                        1
                        "// intent: deploy\ncall w = fs.write [\"site.txt\", \"v2\"]\ncall r = shell.run [\"deploy\"]\nr"
                    cell 2 "// intent: finish\nfinish {\"kind\":\"done\",\"summary\":\"Deployed\"}"
                    cell 3 "// intent: read it back\ncall v = recall [\"call-1\"]\nv"
                    cell 4 "// intent: finish\nfinish {\"kind\":\"done\",\"summary\":\"Read\"}"
                ]
            )

        let script =
            ScriptedLlm(fun _ -> lock queue (fun () -> if queue.Count > 0 then Some(queue.Dequeue()) else None))

        let env: HostEnv =
            {
                Clock = SystemClock.clock
                Trace = Trace.none
                Llm = script.Llm
                Scope = Scope.root
            }

        let hands: HandsEnv =
            {
                Clock = SystemClock.clock
                FsRead = fs.FsRead
                Fs = fs.Fs
                FsOps = FsOpsOver.create fs.FsRead fs.Fs
                Shell = shell
                Scope = Scope.root
            }

        let variants =
            FakeVariants.create CodeActSlots.read [ "model.role.main", Json.String "test/model" ]

        let store = InMemoryEventLog<Payload>()
        let blobs = InMemoryBlobs()
        let snapshots = InMemorySnapshots()
        let sessions = SessionLog.typed store.Log
        let contexts = ContextLog.typed store.Log

        let settings =
            { SessionSettings.defaults with
                Kinds = Questions.kinds
            }

        let start () =
            task {
                let codeact =
                    CodeAct.create
                        {
                            Sessions = sessions
                            Contexts = contexts
                            Steps = StepJournal.typed store.Log
                            Blobs = Some blobs.Blobs
                            Profile = fun _ -> Eff.ret variants
                            Hands =
                                fun _ ->
                                    Eff.ret (
                                        Ok
                                            {
                                                Env = hands
                                                Workspace = workspace
                                                Os = os
                                                CommandEnv = Inherit []
                                                Interpreter = kernel
                                                Guard = fun _ -> EffResult.ok []
                                                Snapshots = None
                                                BlobRoot = None
                                                Sandbox = None
                                                Variables = []
                                                Jobs = Jobs.none
                                                Agents = Agents.none
                                                Ledger = LedgerHands.none
                                            }
                                    )
                            Catalog = fun _ -> None
                        }

                let! host =
                    Eff.run env (SessionHost.create sessions snapshots.Store codeact.Runner settings)

                return codeact, host
            }

        let alice = Attribution.create "user:alice" "scenario"

        let send host key command =
            Eff.run env (SessionHost.send host "s1" (IdempotencyKey key) alice command)
            |> within

        let events () =
            store.Events(Session.stream "s1")
            |> List.map (EventLog.decode SessionLog.schema)

        let waitFor (what: string) (condition: unit -> bool) =
            task {
                let deadline = DateTime.UtcNow.AddSeconds 60.0

                while not (condition ()) && DateTime.UtcNow < deadline do
                    do! Task.Delay 10

                if not (condition ()) then
                    lines.Add $"timed out: {what}"
            }

        let ended (turn: int) () =
            events ()
            |> List.exists (fun r ->
                match r.Event with
                | Event.TurnEnded(n, _, _) -> n = turn
                | _ -> false)

        let stopHost (codeact: CodeAct<HostEnv, HandsEnv>) host =
            task {
                do! Eff.run env (SessionHost.stop host) |> within
                do! codeact.Close().WaitAsync(TimeSpan.FromSeconds 60.0)
            }

        let! codeact, host = start ()

        let! _ =
            Eff.run env (SessionHost.start host "s1" (IdempotencyKey "start") alice "p1" None)
            |> within

        let! _ = send host "p1" (Command.Prompt("Deploy", PromptMode.Steer))
        do! deploying.Task.WaitAsync(TimeSpan.FromSeconds 60.0)
        do! stopHost codeact host

        let requestOf (host: SessionHost<HostEnv>) =
            task {
                let mutable found = None
                let deadline = DateTime.UtcNow.AddSeconds 60.0

                while found.IsNone && DateTime.UtcNow < deadline do
                    let! state = Eff.run env (SessionHost.state host "s1") |> within
                    found <- state.State.Requests |> List.tryHead

                    if found.IsNone then
                        do! Task.Delay 10

                return found
            }

        // Recovery: twice, as after two crashes in a row.
        let! codeact, host = start ()
        let! first = requestOf host
        do! stopHost codeact host
        let! codeact, host = start ()
        let! second = requestOf host

        match first, second with
        | Some first, Some second ->
            lines.Add(
                kv
                    $"decision {first.Request.Id} ({first.Request.Kind})"
                    (withoutPids (Json.serializeCanonical first.Request.Payload))
            )

            lines.Add $"recovered again: the same request {first.Seq = second.Seq}"
        | _ -> lines.Add "no decision"

        let opened =
            events ()
            |> List.filter (fun r ->
                match r.Event with
                | Event.RequestOpened _ -> true
                | _ -> false)

        lines.Add $"decisions opened: {opened.Length}; model calls before the answer: {script.Requests.Length}"

        let! answered =
            send
                host
                "a1"
                (Command.Answer(
                    "unknown-t1-s1-1",
                    RequestKind.answer
                        Recovery.kind
                        {
                            Option = "rerun"
                            Note = Some "try again"
                        }
                ))

        lines.Add $"answered: {answered}"
        do! waitFor "turn 1" (ended 1)
        let! _ = send host "p2" (Command.Prompt("Read it back", PromptMode.Steer))
        do! waitFor "turn 2" (ended 2)
        lines.Add $"deploy ran {deploys.Value} times"

        for recorded in events () do
            lines.Add $"session {recorded.Seq}: {recorded.Event}"

        for recorded in
            store.Events(StepJournal.stream "s1")
            |> List.map (EventLog.decode StepJournal.schema) do
            lines.Add(
                kv
                    $"journal {recorded.Seq}"
                    (withoutPids (Json.serializeCanonical (StepCodecs.event.Encode recorded.Event)))
            )

        let context =
            store.Events(ContextLog.stream "s1")
            |> List.map (EventLog.decode ContextLog.schema)

        for recorded in context do
            match recorded.Event with
            | ContextEvent.Returned receipt ->
                let shown = receipt.Pieces |> List.map Piece.render |> String.concat "\n"
                lines.Add(kv $"receipt {receipt.Turn}.{receipt.Step} {receipt.Name} error={receipt.IsError}" shown)
            | other -> lines.Add $"context {recorded.Seq}: {other}"

        // The logs replay into the requests sent.
        let! history = Eff.run env (ContextLog.load sessions contexts "s1") |> within

        let cfg =
            PromptSettings.config PromptSettings.defaults [] Exclusions.none ModelCaps.minimal.Caching

        let replies =
            history.Items
            |> List.indexed
            |> List.choose (fun (i, item) ->
                match item with
                | LogItem.Context(_, ContextEvent.Replied reply) -> Some(i, reply)
                | _ -> None)

        for (index, reply), sent in List.zip replies script.Requests do
            let rendered =
                Render.render cfg (Transcript.ofItems (List.take index history.Items)) Live.none

            let replayed =
                Render.request
                    cfg
                    { sent with
                        System = []
                        Messages = []
                        Cache = { sent.Cache with Key = None }
                    }
                    { rendered with
                        Prompt =
                            { rendered.Prompt with
                                Suffix = reply.Shown
                            }
                    }

            lines.Add $"request {reply.Turn}.{reply.Step}: replays: {hash replayed = hash sent}"

        do! stopHost codeact host
        return List.ofSeq lines
    }

/// Compaction (T206): a reply whose prompt reached the threshold of a 20000-token window is summarized
/// beside its cell (`Eff.both`) and recorded before the next call; a cell asks to compact
/// (`history.compact`); the summary requests are the calls before them plus the instruction.
let private compaction () : Task<string list> =
    sessionIn
        (fun reference -> Some(ModelInfo.create reference { Context = 20000; Output = 4096 }))
        "compaction"
        []
        [
            cell 1 "// intent: one\nprint one"
            sized 17000 (cell 2 "// intent: two\ncall w = fs.write [\"count.txt\", \"2\"]\nprint two")
            text "Summary: counted to two in count.txt."
            cell 3 "// intent: compact\ncall r = history.compact [\"the count\"]\nr"
            text "Summary: counted to two."
            cell 4 "// intent: finish\nfinish {\"kind\":\"done\",\"summary\":\"Counted\"}"
        ]

/// A process for a background job: it writes these chunks, then exits with 3; or, `held`, it writes
/// them and runs until it is killed (exit -1). No OS process.
let private jobProc (chunks: byte array list) (held: bool) : Proc =
    let gate = obj ()
    let mutable left = chunks

    let killed =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    {
        Pid = 7
        Write = fun _ _ -> Task.FromResult()
        CloseStdin = fun () -> Task.FromResult()
        Read =
            fun cancellation ->
                task {
                    let next =
                        lock gate (fun () ->
                            match left with
                            | chunk :: rest ->
                                left <- rest
                                Some chunk
                            | [] -> None)

                    match next with
                    | Some chunk -> return Some(Stdout chunk)
                    | None ->
                        if held then
                            do! killed.Task.WaitAsync(cancellation)

                        return None
                }
        Wait =
            fun cancellation ->
                task {
                    if held then
                        do! killed.Task.WaitAsync(cancellation)
                        return -1
                    else
                        return 3
                }
        Kill =
            fun () ->
                killed.TrySetResult() |> ignore
                Task.FromResult()
    }

/// Background jobs (T143): the hands' live jobs over a shell whose processes are scripted (multi-byte
/// text cut between writes, one that runs until killed), the notice of a job that ended, its output
/// from offsets, the bindings' JSON and the step journal's job events.
let private jobs () : Task<string list> =
    task {
        let utf8 = UTF8Encoding(false)
        let bytes = utf8.GetBytes "café ✓ built\nline two\n"
        let told = Collections.Concurrent.ConcurrentQueue<JobNotice>()

        let live =
            LiveJobs<HandsEnv>(fun notice ->
                told.Enqueue notice
                Task.FromResult())

        let fs = InMemoryFs(SystemClock.clock, false)

        let env: HandsEnv =
            {
                Clock = SystemClock.clock
                FsRead = fs.FsRead
                Fs = fs.Fs
                FsOps = Lem.Envd.FsOpsOver.create fs.FsRead fs.Fs
                Shell =
                    {
                        Run = fun _ _ -> Task.FromResult(Error(NotStarted("run", "no commands here")))
                        Spawn =
                            fun spec _ ->
                                match spec.Program with
                                | Program.Script "serve" ->
                                    Task.FromResult(Ok(jobProc [ utf8.GetBytes "listening\n" ] true))
                                | _ -> Task.FromResult(Ok(jobProc [ bytes[0..3]; bytes[4..] ] false))
                    }
                Scope = Scope.root
            }

        let launch (id: string) (command: string) : JobLaunch =
            {
                Session = "s1"
                Id = id
                Command = command
                Cwd = workspace
                Env = Inherit []
                Stdin = None
            }

        let reference (id: string) : JobRef = { Session = "s1"; Id = id }
        let run (effect: Eff<HandsEnv, 'T>) = Eff.run env effect
        let lines = ResizeArray<string>()

        let! started = run (live.Jobs.Start(launch "j1" "make"))
        lines.Add $"started: {Result.isOk started}"

        let! ended =
            run (
                live.Jobs.Wait
                    {
                        Job = reference "j1"
                        TimeoutMs = None
                    }
            )

        lines.Add $"ended: {ended |> Option.map string}"

        for from in [ Some 0L; Some 4L; None ] do
            let! (output: JobOutput option) =
                run (
                    live.Jobs.Read
                        {
                            Job = reference "j1"
                            From = from
                            MaxChars = 16
                        }
                )

            match output with
            | Some output -> lines.Add(Json.serialize (JobCodecs.output.Encode output))
            | None -> lines.Add "no output"

        let! _ = run (live.Jobs.Start(launch "j2" "serve"))
        let! killed = run (live.Jobs.Kill(reference "j2"))
        lines.Add $"killed: {killed |> Option.map string}"
        let! all = run (live.Jobs.List "s1")

        for info in all do
            lines.Add(Json.serialize (JobCodecs.info.Encode info))

        // Closing waits for every job's end: the notices are all told by then.
        do! live.Close()

        for notice in told do
            lines.Add $"notice {notice.Job}: {notice.Note}"

        let status: JobStatus =
            {
                Id = "j1"
                Name = "build"
                Command = "make"
                State = "exited"
                ExitCode = Some 3
                Reason = None
                Bytes = 22L
            }

        lines.Add(Json.serialize (JobBindingCodecs.status.Encode status))

        for event in
            [
                StepEvent.JobStarted
                    {
                        Job = "j1"
                        Name = "build"
                        Command = "make"
                        Cwd = None
                        Call = None
                    }
                StepEvent.JobEnded
                    {
                        Job = "j1"
                        How = JobEnd.Exited 3
                        Bytes = Some 22L
                    }
                StepEvent.JobEnded
                    {
                        Job = "j2"
                        How = JobEnd.Reported "lost"
                        Bytes = None
                    }
            ] do
            let json = StepCodecs.event.Encode event

            match StepCodecs.event.Decode json with
            | Ok back when back = event -> lines.Add(Json.serialize json)
            | other -> lines.Add $"did not read back: {other}"

        return List.ofSeq lines
    }

/// The retyped-text hint (T146b): what earlier receipts showed (a cell's value, a file `read` showed,
/// a kernel restarted since that got the value back), and the hint for cells that retype it, from code
/// with escapes and from texts, or too little of it. The output is what was shown, what each cell
/// retyped and its hint.
let private retyped () : string list =
    let notes =
        [
            for i in 1..8 -> $"Note {i}: the retry loop waits {i * 100} ms before attempt {i + 1} of the upload."
        ]
        |> String.concat "\n"

    let plan =
        [
            for i in 1..6 -> $"Step {i}: move case {i} into Parse.fs and keep its {i * 3} tests green."
        ]
        |> String.concat "\n"

    let receipt (step: int) (name: string) (restarted: bool) (pieces: Piece list) : ContextEvent =
        ContextEvent.Returned
            {
                Turn = 1
                Step = step
                Call = Some $"c{step}"
                Name = name
                Pieces = pieces
                IsError = false
                Restarted =
                    if restarted then
                        Some
                            {
                                Launch = 2
                                Reason = "the previous kernel exited with code 1"
                            }
                    else
                        None
                Approvals = []
                Jobs = []
                JobsEnded = []
                Changed = None
                Activity = []
            }

    let transcript =
        [
            receipt
                1
                "cell"
                false
                [
                    Piece.Text $"Value of Out[\"t1-s1-1\"] (string, {notes.Length} chars):\n{notes}"
                ]
            receipt
                2
                "read"
                false
                [
                    Piece.File
                        {
                            Path = "plan.md"
                            Digest = "sha256:00"
                            Lines = []
                            Text = Receipts.numbered 1 (List.ofArray (plan.Split '\n'))
                            Shown = None
                        }
                ]
            receipt
                3
                "cell"
                true
                [
                    Piece.Text
                        "[A new kernel started for this cell (the previous kernel exited with code 1): names from earlier cells are gone. The values earlier cells returned are back as Out[\"t1-s1-1\"]; `lem.recall(id)` gives back others that were kept.]"
                    Piece.Text "(no output)"
                ]
        ]
        |> List.indexed
        |> List.fold
            (fun t (i, event) ->
                Transcript.applyContext (EventRef.create (StreamId.create "context" "s1") (int64 (i + 1))) event t)
            Transcript.empty

    let shown = Retyped.shown Exclusions.none transcript 1 4

    let cells: CellInput list =
        [
            {
                Code = $"// intent: copy\nlet copy = {Json.quote notes}"
                Texts = []
                TimeoutMs = None
            }
            {
                Code = "// intent: write the plan\ncall w = fs.write [\"plan.md\", \"$plan\"]"
                Texts = [ "plan", plan ]
                TimeoutMs = None
            }
            {
                Code = $"let a = {Json.quote notes}\nlet b = {Json.quote plan}"
                Texts = []
                TimeoutMs = None
            }
            {
                Code = $"let some = {Json.quote (notes.Substring(0, 150))}"
                Texts = []
                TimeoutMs = None
            }
            // An edit's old texts are not counted (T154); the plan beside them is.
            {
                Code =
                    $"// intent: shorten\nawait lem.fs.edit(\"notes.md\", [{{ old: {Json.quote notes}, new: `Notes: ${{n.map(x => `${{x}}`)}}` }}, {{ \"old\": 'a' + \"b\", new: before }}])\nconst copy = {Json.quote plan}"
                Texts = []
                TimeoutMs = None
            }
            {
                Code =
                    "// a regex: /[\"`]/\nconst r = /[\"`]/g\nawait lem.fs.edit(\"notes.md\", { old: before, new: \"x\" })"
                Texts = [ "before", notes ]
                TimeoutMs = None
            }
        ]

    [
        for text in shown -> string text
        for input in cells do
            let found =
                Retyped.find Retyped.MinRun shown (Retyped.unescape input.Code :: (input.Texts |> List.map snd))

            yield string found
            yield string (Retyped.editOld input.Code)

            yield
                (Retyped.probed input
                 |> List.map (fun piece -> string piece.Length)
                 |> String.concat ",")

            match Retyped.hint 200 input shown with
            | [] -> yield "no hint"
            | pieces -> yield Piece.join pieces
    ]

/// A turn's time budget (T155): where turns' time counts from in a session's log (a turn resumed after
/// waiting on jobs goes on with its work's time), cells' and commands' caps, durations, the step's notes
/// and a cut cell's receipt line.
let private timeBudget () : string list =
    let stream = Session.stream "s1"

    let input (id: int64) (content: InputContent) : Input =
        {
            Id = id
            By = Attribution.system "test"
            At = id
            Content = content
        }

    let items =
        [
            Event.PromptSteered(input 1L (InputContent.Text "go"))
            Event.TurnStarted(1, [ 1L ], "p", 1_000L)
            Event.TurnEnded(1, TurnEnd.Completed(TurnResult.Waiting([ "j1" ], [], "CI runs")), 2_000L)
            Event.JobNotified(input 4L (InputContent.JobFinished("j1", "exited 0")))
            Event.TurnStarted(2, [ 4L ], "p", 9_000L)
            Event.TurnEnded(2, TurnEnd.Completed(TurnResult.Done("done", [], None)), 10_000L)
            Event.PromptSteered(input 7L (InputContent.Text "more"))
            Event.TurnStarted(3, [ 7L ], "p", 20_000L)
        ]
        |> List.mapi (fun i event -> LogItem.Session(EventRef.create stream (int64 i + 1L), event))

    let since (turn: int) =
        match TimeBudget.since "s1" turn items with
        | Some instant -> string instant.UnixMicroseconds
        | None -> "none"

    let seconds (value: float) = TimeSpan.FromSeconds value

    let note (budget: float) (left: float) (first: bool) =
        (Instructions.timeLeft (seconds budget) (seconds left) first).Pieces
        |> List.map Piece.render
        |> String.concat ""

    let ms (value: int option) =
        match value with
        | Some value -> string value
        | None -> "none"

    let lefts = [ "-30", -30.0; "2", 2.0; "299.0001", 299.0001; "1000", 1000.0 ]

    let durations =
        [
            "0", 0.0
            "45", 45.0
            "59.6", 59.6
            "270", 270.0
            "599.5", 599.5
            "1199.99", 1199.99
            "3570", 3570.0
            "3900", 3900.0
        ]

    List.concat
        [
            [ for turn in 1..4 -> $"since turn {turn}: {since turn}" ]
            [
                for label, left in lefts ->
                    $"cell timeout with {label} s left: {TimeBudget.cellTimeoutMs 600_000 (Some(seconds left))}"
            ]
            [
                $"cell timeout without a budget: {TimeBudget.cellTimeoutMs 600_000 None}"
                $"bash timeout with a minute left: {ms (TimeBudget.commandTimeoutMs None (Some(seconds 60.0)))}"
                $"bash timeout of a second: {ms (TimeBudget.commandTimeoutMs (Some 1000) (Some(seconds 60.0)))}"
                $"bash timeout without a budget: {ms (TimeBudget.commandTimeoutMs None None)}"
            ]
            [
                for label, value in durations -> $"{label} s reads {TimeBudget.describe (seconds value)}"
            ]
            [
                $"short at 2 min of 20: {TimeBudget.isShort (seconds 1200.0) (seconds 120.0)}"
                $"short at 6 min of 2 h: {TimeBudget.isShort (seconds 7200.0) (seconds 360.0)}"
                note 1200.0 1200.0 true
                note 1200.0 720.0 false
                note 1200.0 90.0 false
            ]
            TimeBudget.stopped 600_000 270_000 (CellOutcome.TimedOut 270_000)
            |> List.map Piece.render
            [
                $"not cut: {(TimeBudget.stopped 600_000 600_000 (CellOutcome.TimedOut 600_000)).Length} pieces"
            ]
        ]

let scenarios: Scenario list =
    [
        Scenario.lines "codeact-retyped-hint" retyped
        Scenario.lines "codeact-time-budget" timeBudget
        Scenario.task "codeact-jobs" jobs
        Scenario.task "codeact-hybrid" hybrid
        Scenario.task "codeact-compaction" compaction
        Scenario.task "codeact-text-only" textOnly
        Scenario.task "codeact-recovery" recovery
    ]
