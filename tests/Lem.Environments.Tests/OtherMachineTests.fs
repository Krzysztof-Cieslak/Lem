/// envd on a machine that is not the host's (T216b): the host finds an envd for the machine's target,
/// uploads it with the provider's `Upload` and starts it with `Exec`. A provider that wraps
/// `lem.env.local` but reports another machine stands in for one (Docker and SSH come with T216c and
/// T501): its uploads copy the file, and the "envd" it gets is a script that runs the `lem` next to
/// these tests.
module Lem.Environments.Tests.OtherMachineTests

open System
open System.IO
open System.Threading
open Expecto
open Lem
open Lem.Effects
open Lem.Environments
open Lem.Environments.Tests.Conformance
open Lem.Environments.Tests.Local
open Lem.Components
open Lem.Ext.EnvLocal
open Lem.Machines.Host
open Lem.Sdk
open Lem.Store

let private none = CancellationToken.None

let private linux (arch: Arch) (libc: Libc) =
    TargetTriple.create Os.Linux arch (Some libc)

/// A directory of envd builds holding, for this machine's target, a script that runs the `lem` next
/// to the tests.
let private envdDirectory () : string =
    let dir = Scratch.directory ()
    let builds = Path.Combine(dir, EnvdBinaries.rid target)
    Directory.CreateDirectory builds |> ignore
    let script = Path.Combine(builds, EnvdBinaries.fileName target)
    File.WriteAllText(script, $"#!/bin/sh\nexec '{binary}' \"$@\"\n")

    File.SetUnixFileMode(script, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)

    dir

/// `lem.env.local`, but its machine is not the host's: its data directory is `machineData`, and an
/// upload copies the file there (making the directories), as `docker cp` or `scp` would.
let private otherMachine (machineData: string) : EnvProvider =
    let local = (contributed ()).Value

    { local with
        Platform =
            fun lease ->
                local.Platform lease
                |> Eff.map (
                    Result.map (fun machine ->
                        { machine with
                            SameHost = false
                            DataDir = machineData
                        })
                )
        Upload =
            fun (_, upload) ->
                Shell.exec
                    "/bin/sh"
                    [
                        "-c"
                        "mkdir -p \"$(dirname \"$2\")\" && cp \"$1\" \"$2\" && if [ \"$3\" = true ]; then chmod +x \"$2\"; fi"
                        "upload"
                        upload.Source
                        upload.Destination
                        (if upload.Executable then "true" else "false")
                    ]
                |> Eff.map (fun result ->
                    match result with
                    | Ok output when output.ExitCode = 0 -> Ok()
                    | Ok output -> Error(ProviderError.Failed(Output.stderrText output))
                    | Error e -> Error(ProviderError.Failed(string e)))
    }

/// A host whose provider reports another machine, with envd found in `envds`.
let private settingsFor (dataDir: string) (machineData: string) (envds: EnvdSources) : EnvsSettings =
    let settings = settings dataDir

    { settings with
        Providers =
            [
                { settings.Providers.Head with
                    Value = otherMachine machineData
                }
            ]
        Envds = envds
    }

let private subject () : ProviderConformance.Subject =
    let dataDir = Scratch.directory ()
    let machineData = Scratch.directory ()
    let local = subject TransportKind.Piped

    let envds =
        {
            Static = None
            Directories = [ envdDirectory () ]
        }

    { local with
        Name = "another machine (lem.env.local), piped"
        Provider = otherMachine machineData
        Start = start (settingsFor dataDir machineData envds)
        ProviderEnv = fun () -> providerEnv dataDir
    }

let private newLog () : EventLog<EnvEvent> =
    EnvLog.typed (InMemoryEventLog<Payload>().Log)

/// A tool component served over HTTP from this process: `tool-1.0.0/bin/tool`, a shell script that
/// prints `tool 1.0.0`, packed with a top directory.
let private toolArchive () : byte array =
    use plain = new MemoryStream()

    do
        use writer =
            new Formats.Tar.TarWriter(plain, Formats.Tar.TarEntryFormat.Ustar, true)

        let add (kind: Formats.Tar.TarEntryType) (path: string) (mode: int) (content: string option) =
            let entry =
                Formats.Tar.UstarTarEntry(
                    kind,
                    path,
                    ModificationTime = DateTimeOffset.UnixEpoch,
                    Mode = enum<UnixFileMode> mode
                )

            match content with
            | Some text -> entry.DataStream <- new MemoryStream(Text.Encoding.UTF8.GetBytes text)
            | None -> ()

            writer.WriteEntry entry

        add Formats.Tar.TarEntryType.Directory "tool-1.0.0" 0o755 None
        add Formats.Tar.TarEntryType.Directory "tool-1.0.0/bin" 0o755 None
        add Formats.Tar.TarEntryType.RegularFile "tool-1.0.0/bin/tool" 0o755 (Some "#!/bin/sh\necho 'tool 1.0.0'\n")

    use gz = new MemoryStream()

    do
        use zip =
            new IO.Compression.GZipStream(gz, IO.Compression.CompressionLevel.Fastest, true)

        zip.Write(plain.ToArray(), 0, int plain.Length)

    gz.ToArray()

/// Where the tool is downloaded from: nothing answers there, so an approved install fails at the
/// download (the Docker tests install a real component, T216d).
let private toolUrl = "https://127.0.0.1:1/tool.tar.gz"

let private toolRef: ComponentRef = { Id = "tool"; Version = "^1.0.0" }

/// The tool's definition, from `url`.
let private toolComponent (url: string) (archive: byte array) : Component =
    { Component.create
          "tool"
          (match SemVer.parse "1.0.0" with
           | Ok v -> v
           | Error e -> failwith e)
          [
              {
                  Platforms = []
                  Method =
                      Archive
                          {
                              Url = url
                              Digest = Sha256(Convert.ToHexStringLower(Security.Cryptography.SHA256.HashData archive))
                              Format = ArchiveFormat.TarGz
                              Strip = 1
                          }
              }
          ] with
        Layout = { Executables = [ "bin/tool" ] }
        Exports =
            {
                Bin = [ "tool", "bin/tool" ]
                Env = []
            }
        Probe =
            Some
                {
                    Argv = [ "bin/tool"; "--version" ]
                    Expect = Some "tool 1.0.0"
                }
    }

/// A host whose environments on the other machine get the tool, installed there by envd, first
/// installs answered by `answer` (each request is recorded).
let private withTool
    (url: string)
    (archive: byte array)
    (answer: ApprovalAnswer)
    (asked: Collections.Concurrent.ConcurrentQueue<ApprovalRequest>)
    (settings: EnvsSettings)
    : EnvsSettings =
    { settings with
        Components =
            {
                Requires = [ toolRef ]
                For =
                    fun machine client ->
                        match
                            Lem.Components.Planner.plan
                                Lem.Components.PlanSettings.defaults
                                [ toolComponent url archive ]
                                [ { Ref = toolRef; By = "test" } ]
                                [ machine.Target ]
                        with
                        | Error errors -> failtest $"no plan: {errors}"
                        | Ok lockfile ->
                            Some(
                                RemoteComponents.over
                                    client
                                    (EnvLayout.join machine.Target.Os machine.DataDir Lem.Components.InstallRoot.DirName)
                                    machine.Target
                                    lockfile
                                    (fun request _ ->
                                        asked.Enqueue request
                                        Threading.Tasks.Task.FromResult answer)
                            )
                Sandboxes = ScriptSandboxes()
            }
    }

[<Tests>]
let lookup =
    testList
        "envd for other machines"
        [
            test "Linux machines get the static build, whatever their C library" {
                Expect.equal (EnvdBinaries.rid (linux Arch.X64 Libc.Glibc)) "linux-musl-x64" "glibc, x64"
                Expect.equal (EnvdBinaries.rid (linux Arch.Arm64 Libc.Musl)) "linux-musl-arm64" "musl, arm64"
                Expect.equal (EnvdBinaries.rid (TargetTriple.create Os.MacOs Arch.Arm64 None)) "osx-arm64" "macOS"

                Expect.equal
                    (EnvdBinaries.fileName (TargetTriple.create Os.Windows Arch.X64 None))
                    (Product.binaryName + ".exe")
                    "Windows"
            }

            test "a static host serves Linux machines of its architecture first, then the directories" {
                let host = linux Arch.X64 Libc.Musl

                let sources =
                    {
                        Static = Some(host, "/opt/lem/lem")
                        Directories = [ "/opt/lem/envd"; "/home/me/.lem/envd/1.0.0" ]
                    }

                Expect.equal
                    (EnvdBinaries.candidates Os.Linux sources (linux Arch.X64 Libc.Glibc))
                    [
                        "/opt/lem/lem"
                        "/opt/lem/envd/linux-musl-x64/" + Product.binaryName
                        "/home/me/.lem/envd/1.0.0/linux-musl-x64/" + Product.binaryName
                    ]
                    "a glibc machine of the same architecture"

                Expect.equal
                    (EnvdBinaries.candidates Os.Linux sources (linux Arch.Arm64 Libc.Glibc))
                    [
                        "/opt/lem/envd/linux-musl-arm64/" + Product.binaryName
                        "/home/me/.lem/envd/1.0.0/linux-musl-arm64/" + Product.binaryName
                    ]
                    "another architecture: only the directories"
            }

            test "the default directories are next to the binary, then the data directory's, by version" {
                let host: HostInfo =
                    {
                        Target = linux Arch.X64 Libc.Glibc
                        DataDir = "/home/me/.lem"
                        Home = "/home/me"
                    }

                let sources = EnvdBinaries.forHost host "/usr/local/bin/lem" false
                Expect.isNone sources.Static "a dynamic build serves only its own machine"

                Expect.equal
                    sources.Directories
                    [ "/usr/local/bin/envd"; "/home/me/.lem/envd/" + Product.Version ]
                    "directories"

                let staticHost = EnvdBinaries.forHost host "/usr/local/bin/lem" true
                Expect.equal staticHost.Static (Some(host.Target, "/usr/local/bin/lem")) "a static build serves itself"
            }

            test "envd goes to the machine's data directory, by version" {
                let machine: EnvMachine =
                    {
                        Target = linux Arch.X64 Libc.Glibc
                        DataDir = "/root/.lem"
                        SameHost = false
                    }

                Expect.equal
                    (EnvdBinaries.destination machine)
                    $"/root/.lem/envd/{Product.Version}/{Product.binaryName}"
                    "destination"
            }
        ]

[<Tests>]
let otherMachines =
    if windows then
        testList "envd on another machine" []
    else
        testList
            "envd on another machine"
            [
                testSequenced (ProviderConformance.tests (subject ()))

                test "envd is uploaded to the machine's data directory and runs from there" {
                    let dataDir = Scratch.directory ()
                    let machineData = Scratch.directory ()

                    let envds =
                        {
                            Static = None
                            Directories = [ envdDirectory () ]
                        }

                    let host = start (settingsFor dataDir machineData envds) (newLog ())

                    try
                        let envs = EnvsHost.envs host

                        match wait (envs.Create (spec TransportKind.Piped) none) with
                        | Ok record ->
                            let uploaded =
                                Path.Combine(machineData, "envd", Product.Version, Product.binaryName)

                            Expect.isTrue (File.Exists uploaded) "uploaded, by version"

                            let handle =
                                wait (envs.Open record.Id none)
                                |> Result.defaultWith (fun e -> failtest (string e))

                            Expect.isFalse handle.Machine.SameHost "another machine"

                            let output =
                                wait (handle.Client.Shell.Run (Command.script "echo $PPID; ps -o args= -p $PPID") none)
                                |> Result.defaultWith (fun e -> failtest (string e))

                            Expect.stringContains (Output.stdoutText output) "envd --stdio" "envd runs"
                            wait (envs.Destroy record.Id none) |> ignore
                        | Error e -> failtest $"create: {e}"
                    finally
                        wait (EnvsHost.stop host)
                }

                test "envd asks the host to approve a first install, then goes on with it" {
                    let archive = toolArchive ()
                    let machineData = Scratch.directory ()
                    let asked = Collections.Concurrent.ConcurrentQueue<ApprovalRequest>()

                    let envds =
                        {
                            Static = None
                            Directories = [ envdDirectory () ]
                        }

                    let settings =
                        settingsFor (Scratch.directory ()) machineData envds
                        |> withTool toolUrl archive (Approved "the test") asked

                    let host = start settings (newLog ())

                    try
                        match wait ((EnvsHost.envs host).Create (spec TransportKind.Piped) none) with
                        | Error(EnvError.NotReady record) ->
                            // Approved, so envd went on: to the download, which nothing answers.
                            let reason = record.Reason |> Option.defaultValue ""
                            Expect.stringContains reason "download failed" $"approved, then fetched: {reason}"

                            match List.ofSeq asked with
                            | [ request ] ->
                                Expect.equal request.Spec.Id "tool" "the host was asked about the tool"
                                Expect.equal request.Holder $"environment:{record.Id}" "for the environment"
                                Expect.equal request.Attempt 1 "its first attempt"
                            | other -> failtest $"expected one approval, got {other}"
                        | other -> failtest $"expected the download to fail, got {other}"
                    finally
                        wait (EnvsHost.stop host)
                }

                test "a first install the host refuses fails the environment, and nothing is installed" {
                    let archive = toolArchive ()
                    let machineData = Scratch.directory ()
                    let asked = Collections.Concurrent.ConcurrentQueue<ApprovalRequest>()

                    let envds =
                        {
                            Static = None
                            Directories = [ envdDirectory () ]
                        }

                    let settings =
                        settingsFor (Scratch.directory ()) machineData envds
                        |> withTool toolUrl archive (Rejected "the person said no") asked

                    let host = start settings (newLog ())

                    try
                        match wait ((EnvsHost.envs host).Create (spec TransportKind.Piped) none) with
                        | Error(EnvError.NotReady record) ->
                            Expect.equal record.Phase Phase.Failed "failed"
                            let reason = record.Reason |> Option.defaultValue ""
                            Expect.stringContains reason "the person said no" "says why"

                            Expect.isFalse
                                (Directory.Exists(Path.Combine(machineData, "runtimes", "tool")))
                                "nothing installed"
                        | other -> failtest $"expected a failure, got {other}"
                    finally
                        wait (EnvsHost.stop host)
                }

                test "without an envd for the machine, the environment fails and says how to build one" {
                    let host =
                        start
                            (settingsFor
                                (Scratch.directory ())
                                (Scratch.directory ())
                                {
                                    Static = None
                                    Directories = [ Scratch.directory () ]
                                })
                            (newLog ())

                    try
                        match wait ((EnvsHost.envs host).Create (spec TransportKind.Piped) none) with
                        | Error(EnvError.NotReady record) ->
                            Expect.equal record.Phase Phase.Failed "failed"
                            let reason = record.Reason |> Option.defaultValue ""
                            Expect.stringContains reason "no envd for" "says what is missing"
                            Expect.stringContains reason "dotnet publish src/Lem.Cli" "and how to build it"

                            if target.Os = Os.Linux then
                                Expect.stringContains reason "LemStaticLinux=true" "the static build, on Linux"
                        | other -> failtest $"expected a failure, got {other}"
                    finally
                        wait (EnvsHost.stop host)
                }
            ]
