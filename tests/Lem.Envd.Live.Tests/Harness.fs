/// envd built from the live interpreters, reached in process (embedded mode), as `lem envd --stdio`
/// in a child process (the binary next to these tests), or as a native binary uploaded into a Docker
/// container (T010).
module Lem.Envd.Live.Tests.Harness

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Lem
open Lem.Effects
open Lem.Effects.Live
open Lem.Envd
open Lem.Envd.Live
open Lem.Rpc

let none = CancellationToken.None
let windows = OperatingSystem.IsWindows()

/// Fails a test instead of hanging it.
let wait (task: Task<'T>) : 'T =
    task.WaitAsync(TimeSpan.FromSeconds 60.0).GetAwaiter().GetResult()

let ok (result: Result<'T, 'E>) : 'T =
    match result with
    | Ok value -> value
    | Error e -> failtest $"expected success, got {e}"

/// Temporary directories under one root per test run, deleted when the process exits.
module Scratch =
    let root =
        Path.Combine(Path.GetTempPath(), "envd-tests-" + Guid.NewGuid().ToString("N"))

    do
        AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
            try
                Directory.Delete(root, true)
            with _ ->
                ())

    /// A new empty directory.
    let directory () =
        let dir = Path.Combine(root, Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        dir

/// envd uploaded into a Docker container (T010). `DOCKER_TESTS=1` (CI's Linux job) requires Docker
/// and a native linux binary: `ENVD_LINUX_BINARY`, else the linux-x64 publish under `artifacts/`
/// (`dotnet publish src/Lem.Cli -c Release -r linux-x64`); the JIT build next to these tests needs a
/// .NET runtime that containers do not have. `DOCKER_TEST_IMAGE` picks the image (git for snapshots).
module Docker =
    let required = Environment.GetEnvironmentVariable "DOCKER_TESTS" = "1"

    let image =
        match Environment.GetEnvironmentVariable "DOCKER_TEST_IMAGE" with
        | null
        | "" -> "buildpack-deps:bookworm-scm"
        | name -> name

    /// Where tests upload the binary in a container: outside every workspace, as a provider would.
    let uploaded = "/opt/lem/" + Product.binaryName

    let private repositoryRoot () =
        let rec up (dir: DirectoryInfo | null) =
            match dir with
            | null -> None
            | dir when File.Exists(Path.Combine(dir.FullName, "Lem.slnx")) -> Some dir.FullName
            | dir -> up dir.Parent

        up (DirectoryInfo AppContext.BaseDirectory)

    /// The native linux binary to upload, if there is one.
    let nativeBinary () : string option =
        match Environment.GetEnvironmentVariable "ENVD_LINUX_BINARY" with
        | null
        | "" ->
            repositoryRoot ()
            |> Option.map (fun root ->
                Path.Combine(root, "artifacts", "publish", "Lem.Cli", "release_linux-x64", Product.binaryName))
            |> Option.filter File.Exists
        | path when File.Exists path -> Some path
        | _ -> None

    /// Runs `docker` with arguments, standard input optional; its exit code and outputs.
    let run (args: string list) (input: string option) : int * string * string =
        let info =
            ProcessStartInfo(
                "docker",
                args,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            )

        try
            match Process.Start info with
            | null -> -1, "", "docker did not start"
            | docker ->
                use docker = docker
                let stdout = docker.StandardOutput.ReadToEndAsync()
                let stderr = docker.StandardError.ReadToEndAsync()

                match input with
                | Some text -> docker.StandardInput.Write text
                | None -> ()

                docker.StandardInput.Close()
                docker.WaitForExit()
                docker.ExitCode, stdout.Result, stderr.Result
        with e ->
            -1, "", e.Message

    /// `docker` that must succeed; its standard output, trimmed.
    let ok (args: string list) : string =
        match run args None with
        | 0, stdout, _ -> stdout.Trim()
        | code, _, stderr ->
            let command = String.concat " " args
            failtest $"docker {command} failed ({code}): {stderr}"

    /// Why the Docker tests cannot run here, if they cannot.
    let unavailable: Lazy<string option> =
        lazy
            (if not (OperatingSystem.IsLinux()) then
                 Some "the Docker tests run on Linux"
             else
                 match nativeBinary () with
                 | None -> Some "no native linux-x64 binary (publish src/Lem.Cli, or set ENVD_LINUX_BINARY)"
                 | Some _ ->
                     match run [ "version"; "--format"; "{{.Server.Os}}" ] None with
                     | 0, stdout, _ when stdout.Trim() = "linux" -> None
                     | _, _, stderr -> Some $"no Docker daemon for linux containers: {stderr.Trim()}")

    /// Containers this test run started, removed when it exits.
    let private started = ConcurrentBag<string>()

    do
        AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
            for container in started do
                run [ "rm"; "--force"; container ] None |> ignore)

    /// Uploads the binary into a container (created or running), as `docker cp` copies a host file.
    /// `docker cp` makes no missing parents (busybox has no /opt), so the directories come with the
    /// copy: a tree holding only `opt/lem/<binary>`, copied into `/`.
    let upload (container: string) =
        match nativeBinary () with
        | Some path ->
            let staging =
                Path.Combine(Path.GetTempPath(), "envd-upload-" + Guid.NewGuid().ToString("N"))

            Directory.CreateDirectory staging |> ignore

            try
                let target = Path.Combine(staging, "opt", "lem")
                Directory.CreateDirectory target |> ignore
                File.Copy(path, Path.Combine(target, Product.binaryName))
                ok [ "cp"; staging + "/."; $"{container}:/" ] |> ignore
            finally
                Directory.Delete(staging, true)
        | None -> failtest "no native binary"

    /// Starts a container that idles, with the binary uploaded; `extra` goes before the image.
    let start (extra: string list) : string =
        let container =
            ok ([ "run"; "--detach"; "--rm" ] @ extra @ [ image; "sleep"; "infinity" ])

        started.Add container
        upload container
        container

    /// Removes a container now.
    let remove (container: string) =
        run [ "rm"; "--force"; container ] None |> ignore

    /// The container the conformance suites share: the host's temporary directory, where the suites
    /// make theirs, is mounted at the same path, so their host-made directories are the environment's; it runs as this user, so the files
    /// it makes can be deleted. The binary is still uploaded, not mounted.
    let shared: Lazy<string> =
        lazy
            (Directory.CreateDirectory Scratch.root |> ignore

             let id (flag: string) =
                 let info = ProcessStartInfo("id", [ flag ], RedirectStandardOutput = true)

                 match Process.Start info with
                 | null -> failtest "id did not start"
                 | child ->
                     use child = child
                     let text = child.StandardOutput.ReadToEnd().Trim()
                     child.WaitForExit()
                     text

             let user = id "-u" + ":" + id "-g"
             let temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath())
             start [ "--user"; user; "--env"; "HOME=/tmp"; "--volume"; $"{temp}:{temp}" ])

/// How a test reaches envd.
[<RequireQualifiedAccess>]
type Reach =
    /// In this process, over the in-process transport (embedded mode).
    | InProcess
    /// `lem envd --stdio` as a child process.
    | Stdio
    /// The native binary uploaded into a Docker container, through `docker exec -i` (T010).
    | Docker

    override this.ToString() =
        match this with
        | InProcess -> "in process"
        | Stdio -> "stdio child"
        | Docker -> "in a Docker container"

/// A connection to envd for a workspace.
type Session =
    {
        Client: EnvClient
        Workspace: string
        State: string
        /// Cuts the connection abruptly (in process only).
        Cut: unit -> unit
        /// Closes the connection and stops envd.
        Close: unit -> unit
    }

    override this.ToString() = $"Session({this.Workspace})"

let connectionEnv () : ConnectionEnv =
    {
        Clock = SystemClock.clock
        Scope = Scope.root
    }

/// The `lem` binary next to the tests.
let binary =
    Path.Combine(AppContext.BaseDirectory, Product.binaryName + (if windows then ".exe" else ""))

let connect (transport: Transport) : EnvClient =
    match wait (Eff.run (connectionEnv ()) (EnvClient.connect transport)) with
    | Ok client -> client
    | Error e -> failtest $"connect failed: {e}"

/// Builds envd in this process.
let startInProcess (options: EnvdOptions) : EnvdInstance =
    match wait (EnvdMain.start options) with
    | Ok instance -> instance
    | Error e -> failtest e

/// Connects to an envd in this process.
let attachInProcess (instance: EnvdInstance) : EnvClient * (unit -> unit) =
    let client, server =
        InProcess.pair
            (256 * 1024)
            (ConnectionLimits.frames ConnectionLimits.defaults)
            (ConnectionLimits.frames ConnectionLimits.defaults)

    EnvdMain.serve instance.Envd server |> ignore

    connect client,
    fun () ->
        client.Abort()
        server.Abort()

/// Starts `<program> <prefix…> envd --stdio` for a workspace.
let private startChildWith
    (program: string, prefix: string list)
    (workspace: string)
    (state: string)
    (retain: int)
    : Process =
    let info =
        ProcessStartInfo(
            program,
            prefix
            @ [
                "envd"
                "--stdio"
                "--workspace"
                workspace
                "--state"
                state
                "--retain"
                string retain
            ],
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        )

    match Process.Start info with
    | null -> failtest "envd did not start"
    | child -> child

/// Starts `lem envd --stdio` for a workspace.
let startChild (workspace: string) (state: string) (retain: int) : Process =
    startChildWith (binary, []) workspace state retain

/// Starts envd for a workspace in the shared container (`docker exec -i`).
let startInContainer (workspace: string) (state: string) (retain: int) : Process =
    let container = Docker.shared.Force()
    startChildWith ("docker", [ "exec"; "-i"; container; Docker.uploaded ]) workspace state retain

let private openWith (reach: Reach) (workspace: string) (options: EnvdOptions -> EnvdOptions) : Session =
    let state = Scratch.directory ()

    match reach with
    | Reach.InProcess ->
        let instance =
            startInProcess (
                options
                    { EnvdOptions.defaults with
                        Workspace = Some workspace
                        State = Some state
                    }
            )

        let client, cut = attachInProcess instance

        {
            Client = client
            Workspace = workspace
            State = state
            Cut = cut
            Close =
                fun () ->
                    wait (EnvClient.close client) |> ignore
                    (instance.Dispose()).Wait(TimeSpan.FromSeconds 30.0) |> ignore
        }
    | Reach.Stdio
    | Reach.Docker ->
        let start =
            if reach = Reach.Docker then
                startInContainer
            else
                startChild

        let child = start workspace state (options EnvdOptions.defaults).Retain

        let transport =
            StreamTransport.create
                (ConnectionLimits.frames ConnectionLimits.defaults)
                child.StandardOutput.BaseStream
                child.StandardInput.BaseStream

        let client = connect transport

        {
            Client = client
            Workspace = workspace
            State = state
            Cut = fun () -> invalidOp "a stdio child cannot reconnect"
            Close =
                fun () ->
                    try
                        wait (EnvClient.close client) |> ignore
                    with _ ->
                        ()

                    if not (child.WaitForExit(TimeSpan.FromSeconds 15.0)) then
                        child.Kill true
                        child.WaitForExit()

                    child.Dispose()
        }

/// Opens envd for a workspace.
let openSession (reach: Reach) (workspace: string) : Session = openWith reach workspace id

/// Opens envd with options.
let openSessionWith (reach: Reach) (workspace: string) (options: EnvdOptions -> EnvdOptions) : Session =
    openWith reach workspace options

/// Sessions behind capability values, so suites that only get the value can close them.
type Sessions() =
    let open' = ConcurrentDictionary<obj, Session>(HashIdentity.Reference)

    member _.Track(key: obj, session: Session) = open'[key] <- session

    member _.Close(key: obj) =
        match open'.TryRemove key with
        | true, session -> session.Close()
        | false, _ -> ()
