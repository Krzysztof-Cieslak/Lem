/// CodeAct turns on the bun-ts kernel (`lem.interpreter.bun-ts`) on the pinned Bun, launched as the
/// product launches it: TypeScript cells, the generated bridge, `finish` validated by the session's
/// TurnResult codec. The pinned Bun is downloaded and digest-checked (skipped offline, required in CI).
module Lem.CodeAct.Tests.LiveTests

open System
open System.IO
open System.Runtime.InteropServices
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Kernel
open Lem.Interpreters
open Lem.Sdk
open Lem.Sessions
open Lem.Prompt
open Lem.Environments
open Lem.Machines.Host
open Lem.CodeAct
open Lem.CodeAct.Tests.Support

let private bun =
    lazy
        (task {
            match! Lem.Kernel.Tests.PinnedBun.executable () with
            | Ok exe -> return exe
            | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                return failtest $"the pinned Bun is not available: {reason}"
            | Error reason -> return skiptest $"the pinned Bun is not available: {reason}"
        })

let private target =
    match TargetTriple.ofRid RuntimeInformation.RuntimeIdentifier with
    | Some target -> target
    | None -> failwith $"no target for {RuntimeInformation.RuntimeIdentifier}"

let private hostEnvironment () =
    Environment.GetEnvironmentVariables()
    |> Seq.cast<Collections.DictionaryEntry>
    |> Seq.choose (fun entry ->
        match entry.Key, entry.Value with
        | (:? string as name), (:? string as value) -> Some(name, value)
        | _ -> None)
    |> List.ofSeq

/// The bun-ts interpreter for a fixture rooted at `root`: each launch gets its own owned directories.
let private bunTs (exe: string) (root: string) : Interpreter<HandsEnv> =
    Interpreter.ofProvider
        { KernelOptions.defaults with
            ExitGrace = TimeSpan.FromSeconds 3.0
        }
        (fun launch ->
            {
                Provider = Lem.Ext.InterpreterBunTs.BunTs.provider
                Runtime = Lem.Ext.RuntimeBun.RuntimeBun.runtime
                Installed =
                    [
                        {
                            Id = "bun"
                            Version = Lem.Ext.RuntimeBun.RuntimeBun.bunComponent.Version
                            Dir = Path.GetDirectoryName exe |> nonNull
                            Bin = [ "bun", exe ]
                            Env = []
                        }
                    ]
                AssetsRoot = Lem.Kernel.Tests.Repo.path [ "artifacts"; "kernel-bun-ts"; "assets" ]
                Launch =
                    {
                        Target = target
                        Owned = OwnedDirs.under (Path.Combine(root, "owned", string launch))
                        Workspace = Some(Path.Combine(root, "workspace"))
                        ProjectTrusted = false
                        HostEnvironment = hostEnvironment ()
                    }
            })

let private g = Lem.Product.kernelGlobal

/// Runs a test on a fixture with the bun-ts interpreter, and disposes it.
let private live (name: string) (selections: (string * Json) list) (body: Fixture -> Task<unit>) : unit -> Task =
    fun () ->
        task {
            let! exe = bun.Force()
            use f = createWith name selections (bunTs exe)
            do! body(f).WaitAsync(TimeSpan.FromSeconds 180.0)
        }

/// The pinned Bun as the component an environment installed.
let private bunComponent (exe: string) : InstalledComponent =
    {
        Id = "bun"
        Version = Lem.Ext.RuntimeBun.RuntimeBun.bunComponent.Version
        Dir = Path.GetDirectoryName exe |> nonNull
        Bin = [ "bun", exe ]
        Env = []
    }

/// `SANDBOX_TESTS=1`: CI provides a confining sandbox driver on Linux and macOS.
let private sandboxRequired () =
    Environment.GetEnvironmentVariable "SANDBOX_TESTS" = "1"

/// What sandboxed the environment `localEnvironmentOn` opened for a fixture, by its root directory
/// (tests run in parallel, on hosts with different drivers).
let private sandboxes =
    Collections.Concurrent.ConcurrentDictionary<string, EnvSandboxInfo>()

let private sandboxOf (f: Fixture) : EnvSandboxInfo option =
    match sandboxes.TryGetValue f.Root with
    | true, sandbox -> Some sandbox
    | _ -> None

/// Hands in an environment of `lem.env.local` with envd embedded in this process, created on the
/// fixture's workspace and opened through the host's `IEnvs`, as the composition root does, on a
/// host whose `sandbox.driver` is `driver` (`auto` opts in; `none`, the default, T137); the session's
/// agent has these sandbox overrides.
let private localEnvironmentOn
    (driver: string)
    (overrides: SandboxOverrides)
    (exe: string)
    (root: string)
    (workspace: string)
    (cleanup: ResizeArray<unit -> Task>)
    =
    let wait (task: Task<'T>) =
        task.WaitAsync(TimeSpan.FromSeconds 120.0).GetAwaiter().GetResult()

    let dataDir = Path.Combine(root, "data")
    Directory.CreateDirectory dataDir |> ignore
    let log = InMemoryEventLog<EnvEvent>()

    let host =
        Lem.Environments.Tests.Local.startWith
            [ "sandbox.driver", Json.String driver ]
            (Lem.Environments.Tests.Local.settings dataDir)
            log.Log

    cleanup.Add(fun () -> EnvsHost.stop host)
    let envs = EnvsHost.envs host

    let spec =
        { (EnvSpec.create "dev" Lem.Ext.EnvLocal.EnvLocal.Kind
           |> EnvSpec.withWorkspace workspace) with
            Transport = Some TransportKind.InProcess
        }

    let record =
        match wait (envs.Create spec Threading.CancellationToken.None) with
        | Ok record -> record
        | Error e -> failtest $"the environment was not created: {e}"

    let handle =
        match wait (envs.Open record.Id Threading.CancellationToken.None) with
        | Ok handle -> handle
        | Error e -> failtest $"the environment did not open: {e}"

    let plan: KernelPlan =
        {
            Provider = Lem.Ext.InterpreterBunTs.BunTs.provider
            Runtime = Lem.Ext.RuntimeBun.RuntimeBun.runtime
            Options =
                { KernelOptions.defaults with
                    ExitGrace = TimeSpan.FromSeconds 3.0
                }
            ProjectTrusted = false
            Launcher = HostEnvironment.scrub (hostEnvironment ())
            Guard = fun _ -> EffResult.ok []
            Sandbox = overrides
        }

    sandboxes[root] <- handle.Sandbox.Info

    EnvHands.ofHandle
        Lem.Effects.Live.SystemClock.clock
        (Lem.Effects.Live.SystemIds.create Lem.Effects.Live.SystemClock.clock)
        Scope.root
        plan
        "s1"
        { handle with
            Installed = [ bunComponent exe ]
        }


/// Runs a test on a fixture whose hands are an environment of the local provider on a host whose
/// `sandbox.driver` is `driver`, and disposes it.
let private inEnvironmentOn
    (driver: string)
    (overrides: SandboxOverrides)
    (name: string)
    (body: Fixture -> Task<unit>)
    : unit -> Task =
    fun () ->
        task {
            let! exe = bun.Force()

            use f =
                createOn
                    name
                    []
                    (fun root workspace cleanup -> localEnvironmentOn driver overrides exe root workspace cleanup)
                    None
                    (fun _ -> None)

            do! body(f).WaitAsync(TimeSpan.FromSeconds 180.0)
        }

/// `DOCKER_TESTS=1` (CI's static job): Docker and the static Linux envd (`ENVD_LINUX_BINARY`, else the
/// static publish for this machine's architecture under `artifacts/`).
let private dockerRequired () =
    Environment.GetEnvironmentVariable "DOCKER_TESTS" = "1"

let private staticEnvd () : string option =
    match Environment.GetEnvironmentVariable "ENVD_LINUX_BINARY" with
    | null
    | "" ->
        let path =
            Lem.Kernel.Tests.Repo.path
                [
                    "artifacts"
                    "publish"
                    "Lem.Cli"
                    $"static_release_{EnvdBinaries.rid target}"
                    Lem.Product.binaryName
                ]

        if File.Exists path then Some path else None
    | path when File.Exists path -> Some path
    | _ -> None

/// Hands in a container of `lem.env.docker` (T216c) on the fixture's workspace, mounted at its path,
/// running as this user: envd uploaded into it, and the bun-ts kernel's Bun installed there by envd's
/// installer (T216d), approved by the test as the host's grants would.
let private dockerEnvironmentOn (root: string) (workspace: string) (cleanup: ResizeArray<unit -> Task>) =
    let wait (task: Task<'T>) =
        task.WaitAsync(TimeSpan.FromSeconds 300.0).GetAwaiter().GetResult()

    let dataDir = Path.Combine(root, "data")
    Directory.CreateDirectory dataDir |> ignore
    let envds = Path.Combine(root, "envd")
    let builds = Path.Combine(envds, EnvdBinaries.rid target)
    Directory.CreateDirectory builds |> ignore
    File.Copy((staticEnvd ()).Value, Path.Combine(builds, Lem.Product.binaryName))
    let requires = Lem.Ext.InterpreterBunTs.BunTs.provider.Requires

    let components: EnvComponents =
        {
            Requires = requires
            For =
                fun machine client ->
                    match
                        Lem.Components.Planner.plan
                            Lem.Components.PlanSettings.defaults
                            [ Lem.Ext.RuntimeBun.RuntimeBun.bunComponent ]
                            (requires |> List.map (fun r -> { Ref = r; By = "test" }))
                            [ machine.Target ]
                    with
                    | Error errors -> failtest $"no plan for {machine.Target}: {errors}"
                    | Ok lockfile ->
                        Some(
                            RemoteComponents.over
                                client
                                (EnvLayout.join machine.Target.Os machine.DataDir Lem.Components.InstallRoot.DirName)
                                machine.Target
                                lockfile
                                (fun _ _ -> Task.FromResult(Lem.Components.Approved "the test"))
                        )
            Sandboxes = ScriptSandboxes()
        }

    let settings =
        { Lem.Environments.Tests.Local.settings dataDir with
            Providers =
                Lem.Environments.Tests.Local.contributionsOf
                    Lem.Ext.EnvDocker.EnvDocker.extension
                    EnvProviders.contributionType
                    (fun _ -> Lem.Ext.EnvDocker.EnvDocker.Kind)
            Envds =
                {
                    Static = None
                    Directories = [ envds ]
                }
            Components = components
        }

    let log = InMemoryEventLog<EnvEvent>()
    let host = Lem.Environments.Tests.Local.start settings log.Log
    cleanup.Add(fun () -> EnvsHost.stop host)
    let envs = EnvsHost.envs host

    let id (flag: string) =
        let info =
            Diagnostics.ProcessStartInfo("id", [ flag ], RedirectStandardOutput = true)

        match Diagnostics.Process.Start info with
        | null -> failtest "id did not start"
        | child ->
            use child = child
            let text = child.StandardOutput.ReadToEnd().Trim()
            child.WaitForExit()
            text

    let spec =
        { EnvSpec.create "box" Lem.Ext.EnvDocker.EnvDocker.Kind with
            Config =
                Json.Object
                    [
                        "image", Json.String "buildpack-deps:bookworm-scm"
                        "user", Json.String(id "-u" + ":" + id "-g")
                    ]
            Workspace =
                { EnvSpec.defaultWorkspace with
                    Source = MaterializeKind.Mount
                    Path = Some workspace
                }
        }

    let record =
        match wait (envs.Create spec Threading.CancellationToken.None) with
        | Ok record -> record
        | Error e ->
            // A failed environment keeps its container until it is destroyed.
            match e with
            | EnvError.NotReady record -> wait (envs.Destroy record.Id Threading.CancellationToken.None) |> ignore
            | _ -> ()

            failtest $"the environment was not created: {e}"

    // Before the host stops (cleanups run in order).
    cleanup.Insert(0, (fun () -> envs.Destroy record.Id Threading.CancellationToken.None :> Task))

    let handle =
        match wait (envs.Open record.Id Threading.CancellationToken.None) with
        | Ok handle -> handle
        | Error e -> failtest $"the environment did not open: {e}"

    let plan: KernelPlan =
        {
            Provider = Lem.Ext.InterpreterBunTs.BunTs.provider
            Runtime = Lem.Ext.RuntimeBun.RuntimeBun.runtime
            Options =
                { KernelOptions.defaults with
                    ExitGrace = TimeSpan.FromSeconds 3.0
                }
            ProjectTrusted = false
            Launcher = []
            Guard = fun _ -> EffResult.ok []
            Sandbox = SandboxOverrides.none
        }

    sandboxes[root] <- handle.Sandbox.Info

    EnvHands.ofHandle
        Lem.Effects.Live.SystemClock.clock
        (Lem.Effects.Live.SystemIds.create Lem.Effects.Live.SystemClock.clock)
        Scope.root
        plan
        "s1"
        handle

/// Runs a test on a fixture whose hands are a Docker container, and disposes it.
let private inDocker (name: string) (body: Fixture -> Task<unit>) : unit -> Task =
    fun () ->
        task {
            if not (dockerRequired ()) then
                skiptest "set DOCKER_TESTS=1 (Docker and the static Linux envd)"

            if (staticEnvd ()).IsNone then
                failtest "DOCKER_TESTS=1, but there is no static Linux envd (ENVD_LINUX_BINARY)"

            use f = createOn name [] dockerEnvironmentOn None (fun _ -> None)
            do! body(f).WaitAsync(TimeSpan.FromSeconds 300.0)
        }

/// On a host that opted in to the sandbox (`auto`).
let private inEnvironmentWith = inEnvironmentOn Lem.Environments.SandboxSlots.Auto

let private inEnvironment = inEnvironmentWith SandboxOverrides.none

let private seen (f: Fixture) =
    receipts f "s1" |> List.map text |> String.concat "\n---\n"

/// The coding task: make greeting.txt say "hello, world", check it, and finish with evidence.
let private finishCell =
    $"// intent: finish with the command's output as evidence\nawait {g}.finish({{ kind: \"done\", summary: \"The greeting says hello, world\", evidence: [{{ kind: \"command\", summary: `cat greeting.txt: ${{run.stdout.trim()}}` }}], verify: \"cat greeting.txt\" }})"

let private cellsOnly (f: Fixture) : Task<unit> =
    task {
        f.Write("greeting.txt", "hello\n")

        f.Model.AddAll
            [
                Say.cell $"// intent: read the greeting\nconst file = await {g}.fs.read(\"greeting.txt\")\nfile.text"
                Say.cell
                    $"// intent: change the greeting and check it\nawait {g}.fs.write(file.path, file.text.replace(\"hello\", \"hello, world\"))\nconst run = await {g}.shell.run(\"cat greeting.txt\")\nrun.stdout"
                Say.cell finishCell
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Make the greeting say hello, world"
        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)

        match completed ending with
        | TurnResult.Done(summary, [ evidence ], Some "cat greeting.txt") ->
            Expect.equal summary "The greeting says hello, world" "summary"
            Expect.stringContains evidence.Summary "hello, world" "evidence from the kernel's values"
        | other -> failtest $"{other}; receipts: {seen f}"

        Expect.equal (f.Read "greeting.txt") "hello, world\n" "the file changed"
        let rs = receipts f "s1"
        Expect.isFalse (rs |> List.exists (fun r -> r.IsError)) $"no errors: {seen f}"
        Expect.stringContains (text rs[0]) "hello" "the file's text"

        match rs[0].Pieces with
        | [ Piece.Quote quote ] ->
            Expect.equal (quote.Sources |> List.map (fun s -> s.Path)) [ "greeting.txt" ] "provenance"
        | other -> failtest $"{other}"

        Expect.stringContains (requestText f.Model.Requests.Head) g "the bridge's declarations"
    }

let private hybrid (f: Fixture) : Task<unit> =
    task {
        f.Write("greeting.txt", "hello\n")
        let finishing = finishCell.Substring(finishCell.IndexOf '\n' + 1)

        f.Model.AddAll
            [
                Say.tool "read" [ "path", Json.String "greeting.txt" ]
                Say.tool
                    "edit"
                    [
                        "path", Json.String "greeting.txt"
                        "old", Json.String "hello"
                        "new", Json.String "hello, world"
                    ]
                Say.tool "bash" [ "command", Json.String "cat greeting.txt" ]
                Say.cell
                    $"// intent: check and finish\nconst run = await {g}.shell.run(\"cat greeting.txt\")\n{finishing}"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Make the greeting say hello, world"
        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)

        match completed ending with
        | TurnResult.Done(_, [ evidence ], _) -> Expect.stringContains evidence.Summary "hello, world" "evidence"
        | other -> failtest $"{other}; receipts: {seen f}"

        Expect.equal (f.Read "greeting.txt") "hello, world\n" "the file changed"
        let rs = receipts f "s1"
        Expect.isFalse (rs |> List.exists (fun r -> r.IsError)) $"no errors: {seen f}"
    }

/// A reviewer's turn in a read-only sandbox (spec §7.1): its bindings refuse to write (the type
/// level, with or without a driver), and so does the sandbox its commands run in, wherever a driver
/// confines them.
let private reviewer (f: Fixture) : Task<unit> =
    task {
        f.Write("greeting.txt", "hello\n")

        f.Model.AddAll
            [
                Say.cell
                    $"// intent: try to change the workspace, then read it\nconst refused = await {g}.fs.write(\"greeting.txt\", \"changed\").then(() => \"written\", (e) => String(e.message))\nconst run = await {g}.shell.run(\"echo x > made.txt; cat greeting.txt\")\nconst file = await {g}.fs.read(\"greeting.txt\")\nfile.text.trim() + \" | \" + run.stdout.trim() + \" | \" + refused"
                Say.cell
                    $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"Reviewed the greeting\", evidence: [{{ kind: \"command\", summary: \"read greeting.txt\" }}] }})"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Review the greeting"
        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)

        match completed ending with
        | TurnResult.Done _ -> ()
        | other -> failtest $"{other}; receipts: {seen f}"

        Expect.equal (f.Read "greeting.txt") "hello\n" "the binding did not write"
        let first = receipts f "s1" |> List.head |> text
        Expect.stringContains first "hello" "reading works"

        match sandboxOf f with
        | Some sandbox when sandbox.Confines ->
            Expect.stringContains
                first
                "the sandbox does not let this session change"
                $"the write was refused by the sandbox: {seen f}"

            Expect.isFalse (File.Exists(f.File "made.txt")) "the command could not write"
        | Some _ when sandboxRequired () && not (OperatingSystem.IsWindows()) ->
            failtest "a driver must confine the environment's processes here"
        | _ ->
            // Nothing confines (T151): the policy still refuses, and the refusal names no sandbox.
            Expect.stringContains
                first
                "this session's policy does not let it change"
                $"the write was refused by the session's policy: {seen f}"
    }

/// With the sandbox off (the default, T137), a TypeScript cell writes and edits a file outside the
/// workspace through the bindings, as a command could (T151: the grants guard decides; here the
/// plan's guard allows everything), and the data directory stays unread.
let private outsideUnsandboxed (f: Fixture) : Task<unit> =
    task {
        let outside = Path.Combine(f.Root, "outside")
        Directory.CreateDirectory outside |> ignore
        let script = Path.Combine(outside, "t.py")
        let data = Path.Combine(f.Root, "data", "credentials.json")

        f.Model.AddAll
            [
                Say.cell
                    $"// intent: write a script outside the workspace and edit it\nawait {g}.fs.write({Json.quote script}, \"print(1)\\n\")\nawait {g}.fs.edit({Json.quote script}, [{{ old: \"1\", new: \"2\" }}])\nconst refused = await {g}.fs.read({Json.quote data}).then(() => \"read\", (e) => String(e.message))\nrefused"
                Say.cell $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"wrote the script\" }})"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Write a script"
        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)
        Expect.equal (completed ending) (TurnResult.Done("wrote the script", [], None)) $"finished: {seen f}"

        match sandboxOf f with
        | Some sandbox -> Expect.isFalse sandbox.Confines "the default confines nothing"
        | None -> failtest "no environment"

        Expect.equal (File.ReadAllText script) "print(2)\n" "written and edited outside the workspace"
        let first = receipts f "s1" |> List.head
        Expect.isFalse first.IsError $"the cell ran: {seen f}"

        Expect.stringContains
            (text first)
            "this session's policy does not let it read"
            $"the data directory stays unread: {seen f}"
    }

/// A TypeScript cell passes a file of 212 KB to `fs.write` and 100 KB to `shell.run`'s stdin, each
/// in one call: arguments beyond `values.inlineMaxBytes`, within `values.argumentMaxBytes` (T139).
/// The step journal keeps only bounded previews of them.
let private largeArguments (f: Fixture) : Task<unit> =
    task {
        let count =
            if OperatingSystem.IsWindows() then
                "[Console]::In.ReadToEnd().Length"
            else
                "wc -c"

        f.Model.AddAll
            [
                Say.cell
                    $"// intent: write a large file and pipe a large input\nconst text = \"0123456789abcdef\\n\".repeat(12800)\nawait {g}.fs.write(\"big.txt\", text)\nconst run = await {g}.shell.run({Json.quote count}, {{ stdin: text.slice(0, 102400) }})\nrun.stdout.trim()"
                Say.cell $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"wrote big.txt\" }})"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Write a large file"
        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)
        Expect.equal (completed ending) (TurnResult.Done("wrote big.txt", [], None)) $"finished: {seen f}"

        Expect.equal (f.Read "big.txt").Length (17 * 12800) "the whole file"
        let first = receipts f "s1" |> List.head
        Expect.isFalse first.IsError $"the cell ran: {seen f}"
        Expect.stringContains (text first) "102400" "the command got the whole input"

        let started =
            journal f "s1"
            |> List.choose (fun r ->
                match r.Event with
                | StepEvent.HostCallStarted started -> Some started
                | _ -> None)

        Expect.equal (started |> List.map (fun s -> s.Binding)) [ "fs.write"; "shell.run" ] "journaled"

        for s in started do
            Expect.isLessThanOrEqual s.Args.Length (StepJournal.ArgsChars + 1) $"{s.Binding}'s arguments, bounded"
    }

/// A TypeScript cell reads a data file of nearly 2 MB whole and parses it in the kernel, as a
/// Terminal-Bench task needed (1.6 MB of G-code), and searches it by name (T149): its text reaches the
/// kernel as one host call's answer.
let private largeFile (f: Fixture) : Task<unit> =
    task {
        let data =
            String.Join("", [ for i in 1..70_000 -> $"G1 X{i % 200}.5 Y{i % 150}.5 E{i}.25\n" ])
            + "M486 S1 ; the end\n"

        f.Write("print.gcode", data)

        f.Model.AddAll
            [
                Say.cell
                    $"// intent: parse the moves\nconst lines = (await {g}.fs.read(\"print.gcode\")).text.split(\"\\n\")\nconst found = await {g}.repo.grep(\"^M486\", {{ path: \"print.gcode\" }})\nconst moves = lines.filter((l) => l.startsWith(\"G1 \")).length\nmoves + \" moves; marker at \" + found.matches[0].start"
                Say.cell $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"parsed\" }})"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Parse the G-code"
        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)
        Expect.equal (completed ending) (TurnResult.Done("parsed", [], None)) $"finished: {seen f}"
        let first = receipts f "s1" |> List.head
        Expect.isFalse first.IsError $"the cell ran: {seen f}"
        Expect.stringContains (text first) "70000 moves; marker at 70001" "the whole file, in the kernel"
    }

/// A TypeScript cell writes a 50 KB F# file with double backticks and Markdown fences from its texts,
/// byte for byte, and passes a commit message on stdin: no escaping in the code (T140). Cells are
/// type-checked, so texts are declared to the checker; a name TypeScript cannot bind is refused.
let private texts (f: Fixture) : Task<unit> =
    task {
        let posix = fsharpWithBackticks 50000

        let count =
            if OperatingSystem.IsWindows() then
                "[Console]::In.ReadToEnd()"
            else
                "cat"

        f.Model.AddAll
            [
                Say.cellWith
                    $"// intent: add the native layer\nawait {g}.fs.write(\"src/Native.fs\", posix)\nconst run = await {g}.shell.run({Json.quote count}, {{ stdin: message }})\nrun.stdout"
                    [ "posix", posix; "message", "Add `Native.fs`: ``case 1`` and ${x}\n" ]
                Say.cellWith
                    $"// intent: try a reserved word\nawait {g}.fs.write(\"never.txt\", \"x\")"
                    [ "class", "x" ]
                Say.cell
                    $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"added the native layer\" }})"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Add the native layer"
        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)
        Expect.equal (completed ending) (TurnResult.Done("added the native layer", [], None)) $"finished: {seen f}"

        Expect.equal
            (File.ReadAllBytes(f.File(Path.Combine("src", "Native.fs"))))
            (Text.Encoding.UTF8.GetBytes posix)
            "byte for byte"

        let rs = receipts f "s1"
        Expect.isFalse rs[0].IsError $"the cell ran: {seen f}"
        Expect.stringContains (text rs[0]) "Add `Native.fs`: ``case 1`` and ${x}" "the message, on stdin"
        Expect.isTrue rs[1].IsError "a reserved word"
        Expect.stringContains (text rs[1]) "The kernel cannot bind the text \"class\"" $"which: {seen f}"
        Expect.isFalse (File.Exists(f.File "never.txt")) "nothing ran"
    }

/// TypeScript cells end with what bindings returned and with a long string: their receipts show them
/// as the direct tools would, from the values' JSON the kernel encodes (T203a).
let private readable (f: Fixture) : Task<unit> =
    task {
        f.Write("greeting.txt", "hello\n")

        f.Model.AddAll
            [
                Say.cell $"// intent: run a command\nconst found = await {g}.shell.run(\"echo hi\")\nfound"
                Say.cell $"// intent: read the greeting\nawait {g}.fs.read(\"greeting.txt\")"
                Say.cell "// intent: a long string\n\"x\".repeat(500)"
                Say.cell $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"looked\" }})"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Look around"
        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)
        Expect.equal (completed ending) (TurnResult.Done("looked", [], None)) $"finished: {seen f}"

        let rs = receipts f "s1"
        Expect.stringContains (text rs[0]) "(RunResult):\n$ echo hi\nexit code 0\nhi" $"a command's result: {seen f}"

        match
            rs[1].Pieces
            |> List.tryPick (fun p ->
                match p with
                | Piece.File view -> Some view
                | _ -> None)
        with
        | Some view -> Expect.equal view.Text "     1\thello" "a file's numbered lines"
        | None -> failtest $"no file piece: {seen f}"

        Expect.stringContains (text rs[2]) "(string, 500 chars):\nxxxxx" "a string's text"
    }

/// TypeScript cells read a range, replace exactly its lines, edit by text with two changes, and find
/// the first range stale (T204a): the bindings' declarations type-check, and the receipts show the
/// lines read and the lines each edit left.
let private anchored (f: Fixture) : Task<unit> =
    task {
        f.Write("notes.md", "one\ntwo\nthree\nfour\n")

        f.Model.AddAll
            [
                Say.cell $"// intent: read two lines\nconst r = await {g}.fs.read(\"notes.md\", {{ lines: [2, 3] }})\nr"
                Say.cell
                    $"// intent: replace them\nconst e = await {g}.fs.editRange(r, r.text.replace(\"two\", \"TWO\"))\ne"
                Say.cell
                    $"// intent: edit by text\nawait {g}.fs.edit(\"notes.md\", [{{ old: \"one\", new: \"ONE\" }}, {{ old: \"four\", new: \"FOUR\", all: true }}])"
                Say.cell
                    $"// intent: the first range again\nconst stale = await {g}.fs.editRange(r, \"x\").then(() => \"applied\", (e) => e.data.code + \": \" + JSON.stringify(e.data.data.text))\nstale"
                Say.cell $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"edited the notes\" }})"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Edit the notes"
        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)
        Expect.equal (completed ending) (TurnResult.Done("edited the notes", [], None)) $"finished: {seen f}"
        Expect.equal (f.Read "notes.md") "ONE\nTWO\nthree\nFOUR\n" "edited"
        let rs = receipts f "s1"

        let files (r: Receipt) =
            r.Pieces
            |> List.choose (fun p ->
                match p with
                | Piece.File view -> Some view
                | _ -> None)

        match files rs[0] with
        | [ view ] ->
            Expect.equal view.Text "     2\ttwo\n     3\tthree" $"the range's lines: {seen f}"
            Expect.equal view.Lines [ Lem.Models.LineRange.create 2 3 ] "seen"
        | other -> failtest $"{other}: {seen f}"

        Expect.stringContains (text rs[1]) "Edited notes.md (1 replacement)." $"a range replaced: {seen f}"
        Expect.stringContains (text rs[1]) "2\tTWO\n     3\tthree" "the lines it left"
        Expect.stringContains (text rs[2]) "Edited notes.md (2 replacements)." $"edited by text: {seen f}"
        Expect.stringContains (text rs[3]) "stale: \"TWO\\nthree\\n\"" $"stale, with the lines there now: {seen f}"

        let started =
            journal f "s1"
            |> List.choose (fun r ->
                match r.Event with
                | StepEvent.HostCallStarted started -> Some started.Binding
                | _ -> None)

        Expect.equal started [ "fs.editRange"; "fs.edit"; "fs.editRange" ] "edits are journaled, reads are not"
    }

let private rejected (f: Fixture) : Task<unit> =
    task {
        f.Model.AddAll
            [
                Say.cell $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \" \" }})"
                Say.cell $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"done it\" }})"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Finish"
        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)
        Expect.equal (completed ending) (TurnResult.Done("done it", [], None)) "accepted"
        let rs = receipts f "s1"
        Expect.isTrue rs[0].IsError "rejected"
        Expect.stringContains (text rs[0]) "the summary must say what was done" "the reasons"
    }

/// The host stops while a TypeScript cell waits: the decision shows what the cell printed; after the
/// answer, the next cell reads the value an earlier cell returned back from the journal.
let private crashed (f: Fixture) : Task<unit> =
    task {
        f.Model.AddAll
            [
                Say.cell "// intent: count the rows\n({ rows: 3 })"
                Say.cell "// intent: wait for the deploy\nconsole.log(\"deploying\")\nawait new Promise(() => {})"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Deploy"

        do!
            until "the waiting cell's output is journaled" (fun () ->
                journal f "s1"
                |> List.exists (fun r ->
                    match r.Event with
                    | StepEvent.Printed printed -> printed.Text.Contains "deploying"
                    | _ -> false))

        do! restart f
        let! _ = state f "s1"
        let! request = opened f "s1" "unknown-t1-s2-1"

        match Recovery.payload.Decode request.Request.Payload with
        | Ok card -> Expect.stringContains card.Evidence.Output "deploying" "what the cell printed"
        | Error issues -> failtest (Lem.Contracts.Issue.render issues)

        f.Model.AddAll
            [
                Say.cell
                    $"// intent: read the rows back\nconst r = await {g}.recall(\"t1-s1-1\") as {{ rows: number }}\n[(Out[\"t1-s1-1\"] as {{ rows: number }}).rows, r.rows]"
                Say.cell $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"deployed\" }})"
            ]

        let! _ =
            send
                f
                "s1"
                "a1"
                (Lem.Sessions.Command.Answer(
                    "unknown-t1-s2-1",
                    RequestKind.answer Recovery.kind { Option = "completed"; Note = None }
                ))

        let! ending = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)
        Expect.equal (completed ending) (TurnResult.Done("deployed", [], None)) $"finished: {seen f}"
        let read = receipts f "s1" |> List.find (fun r -> r.Step = 3)
        Expect.stringContains (text read) "the host restarted" "a new kernel"
        Expect.stringContains (text read) "[3, 3]" $"Out and recall give the value back: {seen f}"
    }

/// TypeScript cells start background jobs (T143): one waited for in the cell, one the turn ends
/// waiting for, whose end starts the next turn. The prompt pack's examples of jobs type-check in the
/// session's kernel, which declares them.
let private backgroundJobs (f: Fixture) : Task<unit> =
    task {
        f.Model.AddAll
            [
                Say.cell
                    $"// intent: build in the background and wait for it\nconst job = await {g}.jobs.start(\"echo built\", {{ name: \"build\" }})\nconst status = await {g}.jobs.wait(job.id, {{ timeoutMs: 60000 }})\nconst out = await {g}.jobs.output(job.id)\njob.id + \" | \" + status.state + \" | \" + status.exitCode + \" | \" + out.text.trim()"
                Say.cell
                    $"// intent: wait for a slower job outside the turn\nconst slow = await {g}.jobs.start(\"sleep 1; echo later\")\nawait {g}.finish({{ kind: \"waiting\", jobs: [slow.id], note: \"the slow build\" }})"
                Say.cell $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"Both jobs built\" }})"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Build twice"
        let! first = (ended f "s1" 1).WaitAsync(TimeSpan.FromSeconds 180.0)

        match completed first with
        | TurnResult.Waiting([ "j2" ], [], _) -> ()
        | other -> failtest $"{other}; receipts: {seen f}"

        Expect.stringContains (text (receipts f "s1").Head) "j1 | exited | 0 | built" $"waited for: {seen f}"
        let! second = (ended f "s1" 2).WaitAsync(TimeSpan.FromSeconds 180.0)
        Expect.equal (completed second) (TurnResult.Done("Both jobs built", [], None)) "resumed"

        Expect.stringContains
            (requestText (List.last f.Model.Requests))
            "Job j2 finished: `sleep 1; echo later` exited with code 0"
            "the notice"

        match f.Kernel "s1" with
        | None -> failtest "no kernel"
        | Some kernel ->
            let examples =
                Lem.Sdk.PromptStyle.all
                |> List.collect (fun style -> (Lem.Ext.InterpreterBunTs.BunTs.promptPack style).Examples)
                |> List.filter (fun example -> example.Code.Contains(g + ".jobs."))
                |> List.distinct

            Expect.isNonEmpty examples "the prompt shows jobs"

            for example in examples do
                match!
                    run
                        f
                        (Kernel.check
                            kernel
                            {
                                CellId = "example"
                                Code = example.Code
                            })
                with
                | Ok checkedCell -> Expect.isEmpty (checkedCell.Diagnostics |> List.map string) example.Title
                | Error e -> failtest $"{e}"
    }

[<Tests>]
let tests =
    testList
        "CodeAct on bun-ts"
        [
            testTask "TypeScript cells start background jobs, wait for one and end the turn waiting for another" {
                do! live "live-jobs" [] backgroundJobs ()
            }

            testTask "cells-only: TypeScript cells read, edit, run a command and finish with evidence" {
                do! live "live-cells" [] cellsOnly ()
            }

            testTask "hybrid: read, edit and bash, then a TypeScript cell finishes" {
                do! live "live-hybrid" [ "agent.actionSurface", Json.String "hybrid" ] hybrid ()
            }

            testTask "cells-only, in an environment of the local provider opened through IEnvs" {
                let checkedIn (f: Fixture) =
                    task {
                        do! cellsOnly f

                        match sandboxOf f with
                        | Some sandbox when sandboxRequired () && not (OperatingSystem.IsWindows()) ->
                            Expect.isTrue sandbox.Confines $"the kernel ran in the sandbox: {sandbox}"
                        | _ -> ()
                    }

                do! inEnvironment "live-env" checkedIn ()
            }

            testTask "cells-only, in a Docker container: envd uploaded, Bun installed there, the kernel runs there" {
                let inContainer (f: Fixture) =
                    task {
                        do! cellsOnly f

                        // A second turn: where the kernel runs.
                        f.Model.AddAll
                            [
                                Say.cell
                                    $"// intent: where am I\nconst os = await {g}.shell.run(\"grep ^ID= /etc/os-release\");\nconst p = await import(\"node:process\");\n`${{p.execPath}} | ${{os.stdout.trim()}}`"
                                Say.cell
                                    $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"Looked around\", evidence: [{{ kind: \"command\", summary: \"grep /etc/os-release\" }}] }})"
                            ]

                        do! prompt f "s1" "p2" "Where do you run?"
                        let! _ = (ended f "s1" 2).WaitAsync(TimeSpan.FromSeconds 180.0)

                        let where =
                            match receipts f "s1" |> List.map text |> List.tryFind (fun t -> t.Contains "ID=") with
                            | Some where -> where
                            | None -> failtest $"no receipt says where: {seen f}"

                        Expect.stringContains
                            where
                            "/opt/lem/runtimes/bun/"
                            $"the kernel's Bun is the container's: {where}"

                        Expect.stringContains where "ID=debian" $"its commands run in the image: {where}"
                    }

                do! inDocker "live-docker" inContainer ()
            }

            testTask "a reviewer's read-only sandbox, in an environment: bindings and commands cannot write" {
                do! inEnvironmentWith SandboxOverrides.readOnly "live-reviewer" reviewer ()
            }

            testTask
                "with the sandbox off, the bindings write and edit outside the workspace; the data directory stays unread" {
                do! inEnvironmentOn SandboxDrivers.NoSandbox SandboxOverrides.none "live-outside" outsideUnsandboxed ()
            }

            testTask "a cell passes a large file and a large input in one host call each" {
                do! live "live-large" [] largeArguments ()
            }

            testTask "a cell reads a data file of nearly 2 MB whole, parses it and searches it by name" {
                do! live "live-large-file" [] largeFile ()
            }

            testTask "a TypeScript cell writes a file with backticks from its texts, byte for byte" {
                do! live "live-texts" [ "codeact.cell.typeCheck", Json.Bool true ] texts ()
            }

            testTask "TypeScript cells' values show as their bindings' tools would" {
                do! live "live-readable" [] readable ()
            }

            testTask "TypeScript cells read a range, replace its lines, edit by text and find a range stale" {
                do! live "live-anchored" [] anchored ()
            }

            testTask "a rejected finish throws in the TypeScript cell, and the next one is accepted" {
                do! live "live-finish" [] rejected ()
            }

            testTask "a host stopped during a TypeScript cell: a decision with its output, then values back" {
                do! live "live-crash" [] crashed ()
            }
        ]
