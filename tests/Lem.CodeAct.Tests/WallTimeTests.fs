/// A cell's wall time (T304k): host calls count, waits in the guard (a person asked) do not, the cell tool's
/// `timeoutMs` overrides it within the cap, and a cell stopped at it names the runs that go on.
module Lem.CodeAct.Tests.WallTimeTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Kernel
open Lem.Rpc
open Lem.Variants
open Lem.CodeAct
open Lem.CodeAct.Tests.Support

let private reviewer: AgentInfo =
    {
        Name = "reviewer"
        Binding = "reviewer"
        Description = "Reviews a change."
        InputType = "ReviewRequest"
        Input = Codec.json.Schema
        OutputType = "Review"
        Output = Codec.json.Schema
    }

/// Agents whose invocations never end on their own: they wait until their call is cancelled. `Invoked`
/// completes once an invocation reached the agent, `Cancelled` once its call was cancelled: `Abandon`
/// names the run whether or not one did, so only these tell a call that never came from one that was
/// never cancelled.
[<Sealed>]
type private Blocking() =
    let mutable abandoned = 0

    let invoked =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let cancelled =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    member _.Invoked: Task = invoked.Task
    member _.Cancelled: Task = cancelled.Task
    member _.Abandoned = abandoned

    member this.Agents<'K when 'K :> IScope>() : Agents<'K> =
        { Agents.none<'K> with
            List = [ reviewer ]
            Invoke =
                fun _ ->
                    fun env ->
                        task {
                            invoked.TrySetResult() |> ignore

                            try
                                do! Task.Delay(Timeout.Infinite, env.Scope.Cancellation)
                            with :? OperationCanceledException ->
                                cancelled.TrySetResult() |> ignore

                            return Error "stopped waiting"
                        }
            Abandon =
                fun _ ->
                    Interlocked.Increment(&abandoned) |> ignore

                    Task.FromResult
                        [
                            {
                                Run = "agent-1"
                                Kind = "agent"
                                Label = "reviewer"
                                ToldTo = None
                            }
                        ]
        }

    override _.ToString() = "Blocking"

let private cellWithTimeout (code: string) (timeoutMs: int) : Reply =
    Say.tool "cell" [ "code", Json.String code; "timeoutMs", Json.int timeoutMs ]

[<Tests>]
let tests =
    testList
        "wall time"
        [
            test "the cell tool takes timeoutMs; the host caps it, and it raises the cell's own time (T304k)" {
                let decoded =
                    Tools.decode
                        ActionSurface.CellsOnly
                        {
                            Id = "c1"
                            Name = "cell"
                            Arguments = """{"code": "x", "timeoutMs": 5000}"""
                            State = None
                        }

                match decoded with
                | Ok(ToolAction.Cell input) -> Expect.equal input.TimeoutMs (Some 5000) "read"
                | other -> failtest $"{other}"

                let refused =
                    Tools.decode
                        ActionSurface.CellsOnly
                        {
                            Id = "c2"
                            Name = "cell"
                            Arguments = """{"code": "x", "timeoutMs": 0}"""
                            State = None
                        }

                Expect.isError refused "at least 1 ms"
                Expect.equal (CellWall.asked 7_200_000 (Some 99_000_000)) (Some 7_200_000) "capped"
                Expect.equal (CellWall.asked 7_200_000 None) None "none asked"
                Expect.equal (CellWall.ms 1_800_000 None None) 1_800_000 "the slot"
                Expect.equal (CellWall.ms 1_800_000 (Some 3_600_000) None) 3_600_000 "the cell's own"

                Expect.equal
                    (CellWall.ms 1_800_000 (Some 3_600_000) (Some(TimeSpan.FromMinutes 10.0)))
                    600_000
                    "within the turn's time"

                Expect.equal (CellWall.ownMs 600_000 (Some 3_600_000) None) 3_600_000 "raises its own time"
                Expect.equal (CellWall.ownMs 600_000 (Some 1_000) None) 600_000 "never lowers it"

                Expect.equal
                    (Tools.specs (Tools.current ActionSurface.CellsOnly) "typescript"
                     |> List.map (fun (spec: Lem.Models.ToolSpec) -> Json.serialize spec.Parameters)
                     |> List.exists (fun schema -> schema.Contains "timeoutMs"))
                    true
                    "version 3 declares it"

                Expect.isFalse
                    (Tools.specs
                        {
                            Surface = ActionSurface.CellsOnly
                            Version = 2
                        }
                        "typescript"
                     |> List.map (fun (spec: Lem.Models.ToolSpec) -> Json.serialize spec.Parameters)
                     |> List.exists (fun schema -> schema.Contains "timeoutMs"))
                    "version 2 keeps its schema"
            }

            testTask "a cell blocked in a host call is stopped at its wall time, and its receipt names the runs (T304k)" {
                let agents = Blocking()

                let f =
                    createOn
                        "wall-time-stop"
                        []
                        (fun root workspace cleanup ->
                            { localHands (fun _ -> scriptKernel kernelOptions) root workspace cleanup with
                                Agents = agents.Agents()
                            })
                        None
                        (fun _ -> None)

                do!
                    task {
                        // The wall time counts from the cell's start, before the call reaches the guard:
                        // short (it was 300 ms), it could run out on a slow machine before the call
                        // reached the agent at all (T156b).
                        f.Model.AddAll
                            [
                                cellWithTimeout
                                    "// intent: review\ncall r = agents.reviewer [{\"diff\": \"d\"}]\nr"
                                    2000
                                Say.finish "Left it running"
                            ]

                        do! start f "s1"
                        do! prompt f "s1" "p1" "Review it"
                        let! ending = ended f "s1" 1

                        Expect.equal
                            (completed ending)
                            (Lem.Sessions.TurnResult.Done("Left it running", [], None))
                            "the turn goes on"

                        match receipts f "s1" with
                        | first :: _ ->
                            Expect.isTrue first.IsError (text first)
                            Expect.stringContains (text first) "wall time" "says why"
                            Expect.stringContains (text first) "agent-1 (agent reviewer)" "names the run"
                        | other -> failtest $"receipts: {other}"

                        Expect.equal agents.Abandoned 1 "abandoned once"

                        // `Abandon` names the run whether or not the call reached the agent: these tell
                        // a call that never came (the wall time ran out first) from one never cancelled.
                        Expect.isTrue agents.Invoked.IsCompleted "the host call was never invoked"

                        let! stopped = Task.WhenAny(agents.Cancelled, Task.Delay(TimeSpan.FromSeconds 10.0))

                        Expect.isTrue
                            (obj.ReferenceEquals(stopped, agents.Cancelled))
                            "the host call was invoked but not cancelled within 10 s"
                    }
                    |> fun t -> t.WaitAsync(TimeSpan.FromSeconds 120.0)

                (f :> IDisposable).Dispose()
            }

            testTask "the wall clock starts before the kernel sees the cell (T156f)" {
                // On the hands' fake clock, which never moves here: when the host sends the cell, the wall
                // clock's first delay already waits for the whole wall time. Started after the cell, a call
                // of the cell could enter the guard first, and time it spent there would not count.
                let clock = Lem.Effects.Fakes.FakeClock.Create()
                let wall = TimeSpan.FromMilliseconds 3000.0
                let mutable armedAtSend: bool option = None

                let watch (transport: Transport) : Transport =
                    { transport with
                        Send =
                            fun frame cancellation ->
                                match frame with
                                | Frame.Text text when text.Contains "\"cell/run\"" ->
                                    armedAtSend <- Some(clock.Waits wall)
                                | _ -> ()

                                transport.Send frame cancellation
                    }

                let f =
                    createOn
                        "wall-time-first"
                        [ "codeact.cell.wallMs", Json.int (int wall.TotalMilliseconds) ]
                        (fun root workspace cleanup ->
                            let hands =
                                localHands (fun _ -> scriptKernelOver watch kernelOptions) root workspace cleanup

                            { hands with
                                Env = { hands.Env with Clock = clock.Clock }
                            })
                        None
                        (fun _ -> None)

                do!
                    task {
                        f.Model.AddAll
                            [
                                Say.cell "// intent: write\ncall w = fs.write [\"a.txt\", \"hi\"]\nw"
                                Say.finish "Wrote it"
                            ]

                        do! start f "s1"
                        do! prompt f "s1" "p1" "Write it"
                        let! _ = ended f "s1" 1

                        match receipts f "s1" with
                        | first :: _ -> Expect.isFalse first.IsError (text first)
                        | other -> failtest $"receipts: {other}"

                        Expect.equal armedAtSend (Some true) "the wall clock waited when the cell was sent"
                    }
                    |> fun t -> t.WaitAsync(TimeSpan.FromSeconds 120.0)

                (f :> IDisposable).Dispose()
            }

            testTask "a turn cancelled as its cell starts stops the cell once it is sent (T156f)" {
                // On a fake clock that never moves: the interrupt is decided before the cell is sent (it
                // waits for the wall clock), so it must wait until the kernel was asked to run the cell;
                // asking to stop it earlier finds no cell (`Idle`), and the cell runs on. The kernel gets
                // `cell/cancel` once the cell printed (it runs), so the cell stops (`Stopped`), and the
                // grace (`ExitGrace`, on the fake clock) never decides it.
                let clock = Lem.Effects.Fakes.FakeClock.Create()
                let root = scratch "wall-time-cancelled"
                let workspace = IO.Path.Combine(root, "workspace")
                IO.Directory.CreateDirectory workspace |> ignore

                let hands =
                    localHands (fun _ -> scriptKernel kernelOptions) root workspace (ResizeArray())

                let env = { hands.Env with Clock = clock.Clock }
                let mutable cancels = 0

                let setup: KernelSetup =
                    {
                        Versions = KernelProtocol.versions
                        Global = Lem.Product.kernelGlobal
                        Bindings = []
                        ModuleBase = None
                        Limits =
                            {
                                OutputChars = 1000
                                Preview = Limits.defaults
                                InlineBytes = 4096
                                ArgumentBytes = Some 65536
                                OverflowChars = Some 5000
                            }
                        Deterministic = false
                    }

                let script = Lem.Aot.Scenarios.Kernel.ScriptKernel.Kernel ignore
                let frames = ConnectionLimits.frames kernelOptions.Limits
                let clientEnd, serverEnd = InProcess.pair (1 <<< 20) frames frames

                let serverEnv: Lem.Aot.Scenarios.Rpc.TestService.Env =
                    {
                        Clock = Lem.Effects.Live.SystemClock.clock
                        Scope = Scope.root
                    }

                Eff.run serverEnv (Rpc.accept script.Service serverEnd) |> ignore

                let printed =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let watched =
                    { clientEnd with
                        Send =
                            fun frame cancellation ->
                                match frame with
                                | Frame.Text text when text.Contains "\"cell/cancel\"" ->
                                    cancels <- cancels + 1

                                    task {
                                        do! printed.Task
                                        return! clientEnd.Send frame cancellation
                                    }
                                | _ -> clientEnd.Send frame cancellation
                        Receive =
                            fun cancellation ->
                                task {
                                    let! received = clientEnd.Receive cancellation

                                    match received with
                                    | Received.Frame(Frame.Text text) when text.Contains "\"cell/output\"" ->
                                        printed.TrySetResult() |> ignore
                                    | _ -> ()

                                    return received
                                }
                    }

                let terminate () =
                    serverEnd.Abort()
                    script.Kill()
                    Task.FromResult()

                let! connected =
                    Eff.run env (Kernel.connect kernelOptions KernelHost.empty setup terminate watched)

                let k =
                    match connected with
                    | Ok k -> k
                    | Error e -> failtest $"{e}"

                try
                    let kernel = SessionKernel<HandsEnv>("s1")
                    let turn = new CancellationTokenSource()
                    turn.Cancel()

                    let cell: CellRun =
                        {
                            CellId = "c1"
                            Code = "// intent: wait\nprint started\nsleep"
                            Intent = Some "wait"
                            TimeoutMs = None
                            Check = false
                        }

                    let! outcome =
                        (Eff.run env (Eff.catch (kernel.Run(k, cell, Some 3000, turn.Token))))
                            .WaitAsync(TimeSpan.FromSeconds 60.0)

                    match outcome with
                    | Error(e: exn) when (e :? OperationCanceledException) -> ()
                    | other -> failtest $"{other}"

                    Expect.equal cancels 1 "the cell was asked to stop once"

                    // Stopped within the grace (the fake clock never ends it), not killed: the kernel lives.
                    Expect.isFalse (Kernel.exited k).IsCompleted "the kernel lives on"
                finally
                    terminate () |> ignore
            }

            testTask "a call waiting in the guard (a person asked) pauses the wall clock (T304k)" {
                let f =
                    createOn
                        "wall-time-pause"
                        [ "codeact.cell.wallMs", Json.int 1000 ]
                        (fun root workspace cleanup ->
                            let hands = localHands (fun _ -> scriptKernel kernelOptions) root workspace cleanup

                            { hands with
                                Guard =
                                    fun call ->
                                        fun env ->
                                            task {
                                                if call.Binding = "fs.write" then
                                                    do! Task.Delay(TimeSpan.FromSeconds 7.0, env.Scope.Cancellation)

                                                return! hands.Guard call env
                                            }
                            })
                        None
                        (fun _ -> None)

                do!
                    task {
                        f.Model.AddAll
                            [
                                Say.cell "// intent: write after approval\ncall w = fs.write [\"a.txt\", \"hi\"]\nw"
                                Say.finish "Wrote it"
                            ]

                        do! start f "s1"
                        do! prompt f "s1" "p1" "Write it"
                        let! _ = ended f "s1" 1

                        match receipts f "s1" with
                        | first :: _ ->
                            Expect.isFalse first.IsError (text first)
                            Expect.isFalse ((text first).Contains "wall time") "not stopped"
                        | other -> failtest $"receipts: {other}"
                    }
                    |> fun t -> t.WaitAsync(TimeSpan.FromSeconds 120.0)

                (f :> IDisposable).Dispose()
            }
        ]
