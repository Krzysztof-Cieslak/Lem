/// `lem.env.docker` (T216c): its data and settings everywhere; with `DOCKER_TESTS=1` (CI's static
/// job: Docker and the static Linux envd) the provider conformance suite against real containers, a
/// workspace of the image, and the failures a person meets. The envd uploaded is `ENVD_LINUX_BINARY`,
/// else the static linux-musl publish for this machine's architecture under `artifacts/`.
module Lem.Environments.Tests.DockerTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open Expecto
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Environments
open Lem.Environments.Tests.Conformance
open Lem.Environments.Tests.Local
open Lem.Ext.EnvDocker
open Lem.Machines.Host
open Lem.Sdk
open Lem.Store

let private none = CancellationToken.None

let private required = Environment.GetEnvironmentVariable "DOCKER_TESTS" = "1"

/// The image of the tests: git for the snapshot suite, and `/srv` for a workspace of the image.
let private image =
    match Environment.GetEnvironmentVariable "DOCKER_TEST_IMAGE" with
    | null
    | "" -> "buildpack-deps:bookworm-scm"
    | name -> name

let private repositoryRoot () =
    let rec up (dir: DirectoryInfo | null) =
        match dir with
        | null -> None
        | dir when File.Exists(Path.Combine(dir.FullName, "Lem.slnx")) -> Some dir.FullName
        | dir -> up dir.Parent

    up (DirectoryInfo AppContext.BaseDirectory)

/// The static Linux envd to upload.
let private staticEnvd () : string option =
    match Environment.GetEnvironmentVariable "ENVD_LINUX_BINARY" with
    | null
    | "" ->
        repositoryRoot ()
        |> Option.map (fun root ->
            Path.Combine(
                root,
                "artifacts",
                "publish",
                "Lem.Cli",
                $"static_release_{EnvdBinaries.rid target}",
                Product.binaryName
            ))
        |> Option.filter File.Exists
    | path when File.Exists path -> Some path
    | _ -> None

/// Runs a command on the host: its exit code and standard output.
let private host (program: string) (args: string list) : int * string =
    let info =
        ProcessStartInfo(program, args, RedirectStandardOutput = true, RedirectStandardError = true)

    try
        match Process.Start info with
        | null -> -1, ""
        | child ->
            use child = child
            let stdout = child.StandardOutput.ReadToEndAsync()
            child.StandardError.ReadToEnd() |> ignore
            child.WaitForExit()
            child.ExitCode, stdout.Result.Trim()
    with _ ->
        -1, ""

/// Skips, or fails where Docker is required, when the tests cannot run here.
let private requireDocker () =
    if not required then
        skiptest "set DOCKER_TESTS=1 (Docker and the static Linux envd)"

    if not (OperatingSystem.IsLinux()) then
        failtest "DOCKER_TESTS=1, but the Docker provider tests run on Linux"

    match staticEnvd () with
    | None ->
        failtest
            "DOCKER_TESTS=1, but no static envd: set ENVD_LINUX_BINARY or publish src/Lem.Cli -r linux-musl-x64 -p:LemStaticLinux=true"
    | Some _ -> ()

    match host "docker" [ "version"; "--format"; "{{.Server.Os}}" ] with
    | 0, "linux" -> ()
    | _ -> failtest "DOCKER_TESTS=1, but there is no Docker daemon for Linux containers"

/// A directory of envd builds holding the static envd for this machine's architecture, which the
/// containers share (`EnvdBinaries` layout).
let private envdDirectory () : string =
    let dir = Scratch.directory ()
    let builds = Path.Combine(dir, EnvdBinaries.rid target)
    Directory.CreateDirectory builds |> ignore
    File.Copy((staticEnvd ()).Value, Path.Combine(builds, Product.binaryName))
    dir

let private contributedDocker () : Contributed<EnvProvider> =
    contributionsOf EnvDocker.extension EnvProviders.contributionType (fun _ -> EnvDocker.Kind)
    |> List.head

/// A host with the Docker provider, envd found in a directory of builds.
let private dockerSettings (dataDir: string) : EnvsSettings =
    let settings = settings dataDir

    { settings with
        Providers = [ contributedDocker () ]
        Envds =
            {
                Static = None
                Directories = [ envdDirectory () ]
            }
    }

/// The containers run as this user, so the files they make in a mounted workspace are the user's.
let private user () =
    let _, uid = host "id" [ "-u" ]
    let _, gid = host "id" [ "-g" ]
    $"{uid}:{gid}"

let private config (extra: (string * Json) list) : Json =
    Json.Object([ "image", Json.String image; "user", Json.String(user ()) ] @ extra)

/// A spec on a host directory (with `hello.txt`), mounted into the container.
let private mounted (name: string) (path: string) : EnvSpec =
    { EnvSpec.create name EnvDocker.Kind with
        Config = config []
        Workspace =
            { EnvSpec.defaultWorkspace with
                Source = MaterializeKind.Mount
                Path = Some path
            }
    }

let private subject () : ProviderConformance.Subject =
    let dataDir = Scratch.directory ()

    {
        Name = $"docker ({image})"
        Provider = EnvDocker.provider
        Transport = TransportKind.Piped
        Spec = fun () -> mounted "dev" (workspace ())
        SameWorkspace =
            fun other ->
                { mounted "again" other.Workspace.Path.Value with
                    Name = "again"
                }
        Failing =
            fun () ->
                { mounted "missing" (workspace ()) with
                    Config = Json.Object [ "image", Json.String "lem-tests/no-such-image:none" ]
                }
        Start = start (dockerSettings dataDir)
        ProviderEnv = fun () -> providerEnv dataDir
        Lose = fun lease -> host "docker" [ "rm"; "--force"; EnvDocker.containerName lease.Id ] |> ignore
    }

let private newLog () : EventLog<EnvEvent> =
    EnvLog.typed (InMemoryEventLog<Payload>().Log)

let private hostInfoOn (os: Os) : HostInfo =
    {
        Target = TargetTriple.create os Arch.X64 (if os = Os.Linux then Some Libc.Glibc else None)
        DataDir = "/data"
        Home = "/home/me"
    }

[<Tests>]
let data =
    testList
        "lem.env.docker"
        [
            test "its package is valid" { Expect.isEmpty (EnvDocker.check ()) "issues" }

            test "its settings: an image, a user, what it idles with; nothing else" {
                let decode members =
                    Codec.decode EnvDocker.settings (Json.Object members)

                Expect.equal
                    (decode [ "image", Json.String "node:22" ])
                    (Ok
                        {
                            Image = "node:22"
                            User = None
                            Idle = EnvDocker.defaultIdle
                        })
                    "the image alone"

                Expect.isError (decode []) "the image is required"
                Expect.isError (decode [ "image", Json.String "x"; "ports", Json.Array [] ]) "unknown settings"
                Expect.isError (decode [ "image", Json.String "x"; "idle", Json.Array [] ]) "an empty idle command"

                Expect.isOk
                    (Codec.decode EnvDocker.config (Json.Object [ "image", Json.String "x" ]))
                    "the provider's config codec agrees"

                Expect.isError (Codec.decode EnvDocker.config (Json.Object [])) "and refuses what it refuses"
            }

            test "workspaces: a directory of the image, or a host directory mounted at its path" {
                let workspace source path =
                    { EnvSpec.defaultWorkspace with
                        Source = source
                        Path = path
                    }

                let linux = hostInfoOn Os.Linux

                Expect.equal
                    (EnvDocker.workspaceOf linux (workspace MaterializeKind.Existing (Some "/app/")))
                    (Ok("/app", None))
                    "the image's"

                Expect.equal
                    (EnvDocker.workspaceOf linux (workspace MaterializeKind.Mount (Some "/home/me/src")))
                    (Ok("/home/me/src", Some "/home/me/src:/home/me/src"))
                    "mounted at the same path"

                Expect.isError
                    (EnvDocker.workspaceOf linux (workspace MaterializeKind.Existing (Some "app")))
                    "relative"

                Expect.isError
                    (EnvDocker.workspaceOf linux (workspace MaterializeKind.Existing (Some "/app/../etc")))
                    "with .."

                Expect.isError (EnvDocker.workspaceOf linux (workspace MaterializeKind.Existing None)) "no path"

                match EnvDocker.workspaceOf (hostInfoOn Os.Windows) (workspace MaterializeKind.Mount (Some "/x")) with
                | Error(ProviderError.Unsupported _) -> ()
                | other -> failtest $"a Windows host's directory cannot be mounted yet, got {other}"

                match EnvDocker.workspaceOf linux (workspace MaterializeKind.Git (Some "/x")) with
                | Error(ProviderError.Unsupported _) -> ()
                | other -> failtest $"git workspaces are not the Docker provider's, got {other}"
            }

            test "specs are checked against the provider: piped only, existing and mount workspaces" {
                let spec =
                    { mounted "dev" "/src" with
                        Config = Json.Object [ "image", Json.String "node:22" ]
                    }

                Expect.isEmpty (EnvSpecs.check EnvDocker.provider spec) "a mounted workspace"

                let inProcess =
                    { spec with
                        Transport = Some TransportKind.InProcess
                    }

                Expect.isNonEmpty (EnvSpecs.check EnvDocker.provider inProcess) "not in the host's process"

                let noImage = { spec with Config = Json.Object [] }
                Expect.isNonEmpty (EnvSpecs.check EnvDocker.provider noImage) "an image is needed"
            }
        ]

[<Tests>]
let containers =
    testList
        "lem.env.docker in containers"
        [
            test "Docker and the static envd are there when DOCKER_TESTS=1" { requireDocker () }

            if required && OperatingSystem.IsLinux() && (staticEnvd ()).IsSome then
                testSequenced (ProviderConformance.tests (subject ()))

            test "a workspace of the image lives and goes with the container" {
                requireDocker ()
                let host' = start (dockerSettings (Scratch.directory ())) (newLog ())

                try
                    let envs = EnvsHost.envs host'

                    let spec =
                        { EnvSpec.create "image" EnvDocker.Kind with
                            Config = Json.Object [ "image", Json.String image ]
                            Workspace =
                                { EnvSpec.defaultWorkspace with
                                    Source = MaterializeKind.Existing
                                    Path = Some "/srv"
                                }
                        }

                    let record =
                        wait (envs.Create spec none)
                        |> Result.defaultWith (fun e -> failtest $"create: {e}")

                    let handle =
                        wait (envs.Open record.Id none)
                        |> Result.defaultWith (fun e -> failtest $"open: {e}")

                    let machine = handle.Machine
                    Expect.isFalse machine.SameHost "another machine"
                    Expect.equal machine.Target.Os Os.Linux "Linux"
                    Expect.equal machine.Target.Libc (Some Libc.Glibc) "the image's C library"
                    Expect.equal handle.Client.Platform.Workspace "/srv" "envd works in the image's directory"

                    let output =
                        wait (
                            handle.Client.Shell.Run
                                (Command.script "echo made > made.txt; pwd; id -u" |> Command.inDir "/srv")
                                none
                        )
                        |> Result.defaultWith (fun e -> failtest (string e))

                    Expect.equal (Output.stdoutText output) "/srv\n0\n" "as the image's user (root)"

                    let container = EnvDocker.containerName record.Id
                    let code, text = host "docker" [ "exec"; container; "cat"; "/srv/made.txt" ]
                    Expect.equal (code, text) (0, "made") "in the container"
                    wait (envs.Destroy record.Id none) |> ignore
                    let code, _ = host "docker" [ "container"; "inspect"; container ]
                    Expect.notEqual code 0 "the container is gone"
                finally
                    wait (EnvsHost.stop host')
            }

            test "a directory that is not in the image fails the environment, and leaves no container" {
                requireDocker ()
                let host' = start (dockerSettings (Scratch.directory ())) (newLog ())

                try
                    let spec =
                        { EnvSpec.create "nowhere" EnvDocker.Kind with
                            Config = Json.Object [ "image", Json.String image ]
                            Workspace =
                                { EnvSpec.defaultWorkspace with
                                    Source = MaterializeKind.Existing
                                    Path = Some "/no/such/dir"
                                }
                        }

                    match wait ((EnvsHost.envs host').Create spec none) with
                    | Error(EnvError.NotReady record) ->
                        Expect.equal record.Phase Phase.Failed "failed"
                        Expect.stringContains (record.Reason |> Option.defaultValue "") "/no/such/dir" "says which"

                        let code, _ =
                            host "docker" [ "container"; "inspect"; EnvDocker.containerName record.Id ]

                        Expect.notEqual code 0 "no container is left"
                    | other -> failtest $"expected a failure, got {other}"
                finally
                    wait (EnvsHost.stop host')
            }
        ]
