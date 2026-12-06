/// `lem.workflow.fsharp` (spec §8.4, T407): F# workflows. A `.fsx` file in a workflow folder is a script
/// that `#load "lem.fsx"`s the F# workflows library (`Lem.Workflows.FSharp`, which this extension writes
/// beside it) and defines workflows with its `workflow "name" { }` computation expression. The extension
/// compiles it with `dotnet fsi` (lem is Native AOT and carries no F# compiler: the .NET SDK must be
/// installed) with `LEM_WORKFLOWS_EXPORT=1`, so the library prints each workflow's IR as it is defined, and
/// caches the IR by the script's text. A native extension built only on the public SDK; it contributes a
/// `workflow-format` for `.fsx`. See README.md and docs/modules/workflows.md (F# workflows).
module Lem.Ext.WorkflowFSharp.WorkflowFSharp

open System
open System.Collections.Concurrent
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Text.RegularExpressions
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Sdk

/// The extension's id: `lem.workflow.fsharp`.
let id = Product.extensionId "workflow.fsharp"

/// The contribution's id.
[<Literal>]
let Name = "fsharp"

/// The library's file beside the scripts.
[<Literal>]
let LibraryFile = "lem.fsx"

/// The library as lem writes it beside scripts.
let library: string =
    "// Written by lem (lem.workflow.fsharp): the F# workflows library. Do not edit: lem writes it again\n"
    + "// when it differs. Scripts #load it: #load \"lem.fsx\".\n"
    + Library.Source

/// The pinned .NET SDK (T407b): scripts compile with its `dotnet fsi`. One the system has is used
/// when its version is in `SdkRange` (nothing is installed, no grant); otherwise the installer
/// downloads this version from .NET's release index (a first install is a grant: see the message the
/// format gives when it is not allowed).
[<Literal>]
let SdkVersion = "11.0.100"

/// The SDKs of the system that can compile the library: the pinned feature band's.
[<Literal>]
let SdkRange = "~11.0.100"

/// The component's id.
[<Literal>]
let SdkComponentId = "dotnet-sdk"

/// .NET's release index for the SDK's channel.
[<Literal>]
let SdkIndex =
    "https://builds.dotnet.microsoft.com/dotnet/release-metadata/${major}.${minor}/releases.json"

let private sdkFromIndex (extension: string) (format: ArchiveFormat) : InstallMethod =
    ReleaseIndex
        {
            Index = SdkIndex
            Select = $"releases[*].sdks[version=${{version}}].files[rid=${{rid}}][name$={extension}]"
            UrlField = "url"
            DigestField = "hash"
            Algorithm = DigestAlgorithm.Sha512
            Format = format
            Strip = 0
            Trust = IndexTrust.VendorIndex
            Digest = None
        }

/// The SDK as a component: the system's when it is in range, else .NET's archive for the target
/// (a zip on Windows, a tar.gz elsewhere).
let sdkComponent: Component =
    let version =
        match SemVer.parse SdkVersion with
        | Ok version -> version
        | Error message -> invalidOp message

    let windows = TargetTriple.all |> List.filter (fun t -> t.Os = Os.Windows)

    let others = TargetTriple.all |> List.filter (fun t -> t.Os <> Os.Windows)

    { Component.create
          SdkComponentId
          version
          [
              {
                  Platforms = []
                  Method =
                      System
                          {
                              Probe = [ "dotnet"; "--version" ]
                              Constraint = SdkRange
                          }
              }
              {
                  Platforms = windows
                  Method = sdkFromIndex ".zip" ArchiveFormat.Zip
              }
              {
                  Platforms = others
                  Method = sdkFromIndex ".tar.gz" ArchiveFormat.TarGz
              }
          ] with
        Layout =
            {
                Executables = [ "dotnet${exeSuffix}" ]
            }
        Exports =
            {
                Bin = [ "dotnet", "dotnet${exeSuffix}" ]
                Env =
                    [
                        // No telemetry, no first-run banner.
                        "DOTNET_CLI_TELEMETRY_OPTOUT", "1"
                        "DOTNET_NOLOGO", "1"
                        "DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "1"
                    ]
            }
        Probe =
            Some
                {
                    Argv = [ "dotnet${exeSuffix}"; "--version" ]
                    Expect = Some "${version}"
                }
        Size =
            {
                Download = Some(230L * 1024L * 1024L)
                Installed = Some(800L * 1024L * 1024L)
            }
    }

/// What the format requires.
let sdkRef: ComponentRef =
    {
        Id = SdkComponentId
        Version = SdkRange
    }

/// The SDK's `dotnet` and the variables it runs with.
let private dotnetOf (sdk: FormatComponent list) : string * (string * string option) list =
    match sdk |> List.tryFind (fun c -> c.Id = SdkComponentId) with
    | Some c ->
        let dotnet =
            c.Bin
            |> List.tryFind (fun (name, _) -> name = "dotnet")
            |> Option.map snd
            |> Option.defaultValue "dotnet"

        dotnet, c.Env |> List.map (fun (name, value) -> name, Some value)
    | None -> "dotnet", []

/// The line the library prints per workflow (`Registry.Marker`).
[<Literal>]
let Marker = "LEM-WORKFLOW "

let private utf8 = UTF8Encoding(false)

/// IRs by the script's text (and the library's): a script compiles once per text in a host.
let private cache = ConcurrentDictionary<string, Result<Json, string list>>()

let private keyOf (path: string) (text: string) =
    Security.Cryptography.SHA256.HashData(utf8.GetBytes(path + "\n" + text + "\n" + library))
    |> Convert.ToHexString

let private compileError =
    Regex(
        @"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\): error (?<code>FS\d+): (?<message>.*)$",
        RegexOptions.CultureInvariant
    )

/// What `dotnet fsi` said, as problems: compile errors with their lines (the script's own as `line N`).
let problemsOf (path: string) (output: string) : string list =
    let lines = output.Replace("\r\n", "\n").Split('\n')

    let errors =
        lines
        |> Array.choose (fun line ->
            let m = compileError.Match(line.Trim())

            if m.Success then
                let file = m.Groups["file"].Value
                let number = m.Groups["line"].Value
                let code = m.Groups["code"].Value
                let message = m.Groups["message"].Value.Trim()

                let where =
                    if IO.Path.GetFileName file = IO.Path.GetFileName path then
                        $"line {number}"
                    else
                        $"{IO.Path.GetFileName file} line {number}"

                Some $"{where}: {code}: {message}"
            else
                None)
        |> Array.distinct
        |> List.ofArray

    if not errors.IsEmpty then
        errors
    else
        let tail =
            lines
            |> Array.filter (fun l -> l.Trim() <> "")
            |> Array.rev
            |> Array.truncate 12
            |> Array.rev
            |> String.concat "\n"

        [ "the script failed: " + tail ]

/// The workflows a script's output holds (`LEM-WORKFLOW <IR>` lines).
let workflowsOf (output: string) : Result<Json list, string list> =
    output.Replace("\r\n", "\n").Split('\n')
    |> Array.filter (fun l -> l.StartsWith(Marker, StringComparison.Ordinal))
    |> Array.map (fun l -> Json.parse (l.Substring Marker.Length) |> Result.mapError (fun e -> $"{e}"))
    |> List.ofArray
    |> List.fold
        (fun acc r ->
            match acc, r with
            | Ok items, Ok item -> Ok(items @ [ item ])
            | Error es, Error e -> Error(es @ [ e ])
            | Error es, Ok _ -> Error es
            | Ok _, Error e -> Error [ e ])
        (Ok [])

/// The language of the script nodes the format's runtime serves: F# step functions (T407d).
[<Literal>]
let Language = "fsharp"

/// The digest of a script's text, as script nodes name it: `sha256:<hex>`.
let digestOf (text: string) : string =
    "sha256:"
    + (Security.Cryptography.SHA256.HashData(utf8.GetBytes text) |> Convert.ToHexString).ToLowerInvariant()

/// The IR with the script named in its `fsharp` script nodes (`source`: the script's path and digest),
/// where the library left it out: the runtime checks the digest before each new step.
let rec withSource (path: string) (digest: string) (json: Json) : Json =
    match json with
    | Json.Object members ->
        members
        |> List.map (fun (name, value) ->
            match name, value with
            | "script", Json.Object script when
                Json.tryField "language" value = Some(Json.String Language)
                && (Json.tryField "source" value).IsNone
                ->
                name,
                Json.Object(
                    script
                    @ [
                        "source", Json.Object [ "path", Json.String path; "digest", Json.String digest ]
                    ]
                )
            | _ -> name, withSource path digest value)
        |> Json.Object
    | Json.Array items -> Json.Array(items |> List.map (withSource path digest))
    | other -> other

/// Writes the library beside a script when it is missing or differs.
let private ensureLibrary (dir: string) : Eff<IFormatEnv, Result<unit, string>> =
    eff {
        let path = IO.Path.Combine(dir, LibraryFile)

        match! Fs.readText path with
        | Ok text when text = library -> return Ok()
        | _ ->
            match! Fs.writeText path library with
            | Ok() -> return Ok()
            | Error e -> return Error $"cannot write {path}: {e}"
    }

/// Compiles a script: its workflows' IR (an array when it defines several), or its problems; a script
/// that defines none (a helper other scripts load), and the library itself, are not workflows.
let compile (source: WorkflowSource) : Eff<IFormatEnv, Result<Json, string list>> =
    eff {
        if IO.Path.GetFileName source.Path = LibraryFile then
            return Error []
        else
            let key = keyOf source.Path source.Text

            match cache.TryGetValue key with
            | true, known -> return known
            | _ ->
                let dir =
                    IO.Path.GetDirectoryName source.Path |> Option.ofObj |> Option.defaultValue "."

                match! ensureLibrary dir with
                | Error e -> return Error [ e ]
                | Ok() ->
                    match! FormatEnv.require [ sdkRef ] with
                    | Error e -> return Error [ $"F# workflows need the .NET SDK {SdkVersion} (dotnet fsi): {e}" ]
                    | Ok sdk ->
                        let dotnet, variables = dotnetOf sdk

                        let command: Command =
                            {
                                Spec =
                                    {
                                        Program = Program.Exec(dotnet, [ "fsi"; "--quiet"; source.Path ])
                                        Cwd = Some dir
                                        Env = Inherit(("LEM_WORKFLOWS_EXPORT", Some "1") :: variables)
                                    }
                                Stdin = [||]
                            }

                        match! Shell.run command with
                        | Error e ->
                            return Error [ $"F# workflows need the .NET SDK (dotnet fsi), which could not run: {e}" ]
                        | Ok output ->
                            let stdout = utf8.GetString output.Stdout
                            let stderr = utf8.GetString output.Stderr

                            let result =
                                if output.ExitCode <> 0 then
                                    Error(problemsOf source.Path (stderr + "\n" + stdout))
                                else
                                    let stamp = withSource source.Path (digestOf source.Text)

                                    match workflowsOf stdout |> Result.map (List.map stamp) with
                                    | Error es -> Error es
                                    | Ok [] -> Error []
                                    | Ok [ one ] -> Ok one
                                    | Ok many -> Ok(Json.Array many)

                            cache[key] <- result
                            return result
    }

// ---- the step runtime (T407d): a script's process per run, called per step over JSON lines ----

/// The line the script's process prints once it is loaded (`Serve.Ready`).
[<Literal>]
let ReadyLine = "LEM-READY"

/// The prefix of its answers (`Serve.Marker`).
[<Literal>]
let StepMarker = "LEM-STEP "

/// The first input of `dotnet fsi`, once it has loaded the script (`--load`): the library's serve loop,
/// which then reads the requests.
[<Literal>]
let ServeInput = "Lem.Workflows.FSharp.Serve.run ();;\n"

/// A script's process serving its steps: what it prints is read as it comes; answers complete the
/// calls waiting for them (by id), other lines are kept (the last ones) to say why it ended.
[<Sealed>]
type ScriptProcess(proc: Proc, script: string) =
    let ready =
        TaskCompletionSource<Result<unit, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

    let pending =
        ConcurrentDictionary<string, TaskCompletionSource<Result<Json, string>>>()

    let tail = Collections.Generic.Queue<string>()
    let next = ref 0
    let mutable ended: string option = None

    let remember (line: string) =
        lock tail (fun () ->
            tail.Enqueue line

            if tail.Count > 40 then
                tail.Dequeue() |> ignore)

    let answer (line: string) =
        match Json.parse (line.Substring StepMarker.Length) with
        | Ok json ->
            match Json.tryField "id" json with
            | Some(Json.String id) ->
                match pending.TryRemove id with
                | true, waiting ->
                    let result =
                        match Json.tryField "value" json, Json.tryField "error" json with
                        | Some value, _ -> Ok value
                        | None, Some(Json.String e) -> Error e
                        | _ -> Error $"an answer with no value: {line}"

                    waiting.TrySetResult result |> ignore
                | _ -> ()
            | _ ->
                match Json.tryField "error" json with
                | Some(Json.String e) -> remember e
                | _ -> remember line
        | Error _ -> remember line

    let onLine (line: string) =
        let line = line.TrimEnd '\r'

        if line = ReadyLine then
            ready.TrySetResult(Ok()) |> ignore
        elif line.StartsWith(StepMarker, StringComparison.Ordinal) then
            answer line
        elif line.Trim() <> "" then
            remember line

    let whyEnded () =
        let said = lock tail (fun () -> String.concat "\n" tail)

        if said.Trim() = "" then
            "the script's process ended"
        else
            "the script's process ended: " + String.concat "; " (problemsOf script said)

    let pump =
        task {
            let decoders = utf8.GetDecoder(), utf8.GetDecoder()
            let lines = StringBuilder(), StringBuilder()

            let feed (decoder: Decoder, text: StringBuilder) (bytes: byte array) (each: string -> unit) =
                let chars = Array.zeroCreate<char>(decoder.GetCharCount(bytes, 0, bytes.Length))
                decoder.GetChars(bytes, 0, bytes.Length, chars, 0) |> ignore

                for c in chars do
                    if c = '\n' then
                        each (text.ToString())
                        text.Clear() |> ignore
                    else
                        text.Append c |> ignore

            let mutable reading = true

            while reading do
                match! proc.Read CancellationToken.None with
                | Some(OutputChunk.Stdout bytes) -> feed (fst decoders, fst lines) bytes onLine
                | Some(OutputChunk.Stderr bytes) -> feed (snd decoders, snd lines) bytes remember
                | None -> reading <- false

            for text in [ fst lines; snd lines ] do
                if text.Length > 0 then
                    remember (text.ToString())

            let why = whyEnded ()
            ended <- Some why
            ready.TrySetResult(Error why) |> ignore

            for KeyValue(_, waiting) in pending do
                waiting.TrySetResult(Error why) |> ignore
        }

    /// Loaded (it said so), or why not (it ended first).
    member _.Ready: Task<Result<unit, string>> = ready.Task

    /// Whether it ended.
    member _.Ended = ended.IsSome || pump.IsCompleted

    /// Calls a step's function: its value, or why not.
    member _.Call (node: string) (input: Json) (cancellation: CancellationToken) : Task<Result<Json, string>> =
        task {
            let id = string (Interlocked.Increment &next.contents)

            let waiting =
                TaskCompletionSource<Result<Json, string>>(TaskCreationOptions.RunContinuationsAsynchronously)

            pending[id] <- waiting

            let request =
                Json.serialize (Json.Object [ "id", Json.String id; "node", Json.String node; "input", input ])

            do! proc.Write (utf8.GetBytes(request + "\n")) cancellation

            // It may have ended before the call was registered.
            match ended with
            | Some why -> waiting.TrySetResult(Error why) |> ignore
            | None -> ()

            return! waiting.Task.WaitAsync cancellation
        }

    /// Ends it: its input closed, then killed if it has not exited within a few seconds.
    member _.Stop() : Task =
        task {
            do! proc.CloseStdin()

            try
                let! _ = (proc.Wait CancellationToken.None).WaitAsync(TimeSpan.FromSeconds 5.0)
                ()
            with _ ->
                do! proc.Kill()
        }

    /// Kills it.
    member _.Kill() : Task = proc.Kill()

    override _.ToString() = $"{proc} serving {script}"

/// A run's session of a script: the script (path and digest) and its process, started again if it ended.
type private StepSession =
    {
        Script: string
        Digest: string
        Gate: SemaphoreSlim
        mutable Process: ScriptProcess option
    }

/// Sessions by their handle.
let private sessions = ConcurrentDictionary<string, StepSession>()

/// Sessions opened (in this host): the handles' numbers.
let private opened = ref 0

/// Ok if the script is still the text the run's IR came from.
let private unchanged (script: string) (digest: string) (env: IFormatEnv) : Task<Result<unit, string>> =
    task {
        match! Fs.readText script env with
        | Error e -> return Error $"cannot read {script}: {e}"
        | Ok text when String.Equals(digestOf text, digest, StringComparison.OrdinalIgnoreCase) -> return Ok()
        | Ok _ ->
            return
                Error
                    $"{script} changed since the run started (its steps would not be the ones it planned): start a new run"
    }

/// Starts a session's process and waits until the script is loaded: `dotnet fsi` loads the script,
/// then runs the library's serve loop, its first input.
let private launch (session: StepSession) (env: IFormatEnv) : Task<Result<ScriptProcess, string>> =
    task {
        let dir =
            IO.Path.GetDirectoryName session.Script
            |> Option.ofObj
            |> Option.defaultValue "."

        match! ensureLibrary dir env with
        | Error e -> return Error e
        | Ok() ->
            match! FormatEnv.require [ sdkRef ] env with
            | Error e -> return Error $"F# steps need the .NET SDK {SdkVersion} (dotnet fsi): {e}"
            | Ok sdk ->
                let dotnet, variables = dotnetOf sdk

                let spec: ProcSpec =
                    {
                        Program = Program.Exec(dotnet, [ "fsi"; "--quiet"; "--nologo"; $"--load:{session.Script}" ])
                        Cwd = Some dir
                        Env = Inherit(("LEM_WORKFLOWS_EXPORT", None) :: variables)
                    }

                // The process outlives the step that starts it: it is the run's.
                match! env.Shell.Spawn spec CancellationToken.None with
                | Error e -> return Error $"F# steps need the .NET SDK (dotnet fsi), which could not run: {e}"
                | Ok proc ->
                    let started = ScriptProcess(proc, session.Script)

                    try
                        do! proc.Write (utf8.GetBytes ServeInput) env.Scope.Cancellation

                        match! started.Ready.WaitAsync env.Scope.Cancellation with
                        | Ok() -> return Ok started
                        | Error e ->
                            do! started.Kill()
                            return Error e
                    with e ->
                        do! started.Kill()
                        Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw()
                        return Error "unreachable"
    }

/// Opens a run's session of a script: checks it is the text the run's IR came from, starts it.
let openSession (request: WorkflowScriptOpen) : Eff<IFormatEnv, Result<Json, string>> =
    fun env ->
        task {
            match! unchanged request.Source.Path request.Source.Digest env with
            | Error e -> return Error e
            | Ok() ->
                let handle = $"{request.Run}/{Interlocked.Increment &opened.contents}"

                let session =
                    {
                        Script = request.Source.Path
                        Digest = request.Source.Digest
                        Gate = new SemaphoreSlim(1, 1)
                        Process = None
                    }

                match! launch session env with
                | Error e -> return Error e
                | Ok started ->
                    session.Process <- Some started
                    sessions[handle] <- session
                    return Ok(Json.String handle)
        }

/// Calls a step's function in a session, one call at a time; a process that ended (a step ran out of
/// time and was killed) is started again, if the script is unchanged.
let callStep (handle: Json) (call: WorkflowScriptCall) : Eff<IFormatEnv, Result<Json, string>> =
    fun env ->
        task {
            let session =
                match handle with
                | Json.String h ->
                    match sessions.TryGetValue h with
                    | true, s -> Some s
                    | _ -> None
                | _ -> None

            match session with
            | None -> return Error "no such F# step session (it was closed)"
            | Some session ->
                match! unchanged session.Script session.Digest env with
                | Error e -> return Error e
                | Ok() ->
                    do! session.Gate.WaitAsync env.Scope.Cancellation

                    try
                        let! live =
                            match session.Process with
                            | Some p when not p.Ended -> Task.FromResult(Ok p)
                            | _ -> launch session env

                        match live with
                        | Error e -> return Error e
                        | Ok p ->
                            session.Process <- Some p

                            try
                                return! p.Call call.Node call.Input env.Scope.Cancellation
                            with e ->
                                // A call cut short leaves its function running: the process is killed and
                                // the next call starts it again.
                                do! p.Kill()
                                session.Process <- None
                                Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw()
                                return Error "unreachable"
                    finally
                        session.Gate.Release() |> ignore
        }

/// Closes a session: its process ends.
let closeSession (handle: Json) : Eff<IFormatEnv, unit> =
    fun _ ->
        task {
            match handle with
            | Json.String h ->
                match sessions.TryRemove h with
                | true, session ->
                    match session.Process with
                    | Some p -> do! p.Stop()
                    | None -> ()
                | _ -> ()
            | _ -> ()
        }

/// The runtime of `fsharp` script nodes: F# step functions of `.fsx` workflows (T407d).
let runtime: WorkflowScriptRuntime =
    {
        Language = Language
        Open = openSession
        Call = callStep
        Close = closeSession
    }

/// The format: `.fsx` files.
let format: WorkflowFormatter =
    {
        Description = "F# workflows: scripts with the workflow { } computation expression, run with dotnet fsi."
        Extensions = [ ".fsx" ]
        Compile = compile
        Runtime = Some runtime
    }

let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description = Some "F# workflows (.fsx scripts in the workflow folders), compiled with dotnet fsi."
        Contributions =
            [
                Declare.contribution WorkflowFormats.contributionType Name
                Declare.contribution ComponentDefinitions.contributionType $"{SdkComponentId}-{SdkVersion}"
            ]
    }

let extension: Extension =
    {
        Manifest = manifest
        Activate =
            Eff.ret (
                Activation.create
                    [
                        Contribution.create WorkflowFormats.contributionType Name format
                        Contribution.create
                            ComponentDefinitions.contributionType
                            $"{SdkComponentId}-{SdkVersion}"
                            sdkComponent
                    ]
                    []
            )
    }
