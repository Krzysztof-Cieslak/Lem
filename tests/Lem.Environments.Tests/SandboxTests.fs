/// Sandboxes in environments (docs/modules/sandbox.md): the conformance suite on every built-in
/// driver that runs here, how the host chooses a driver and builds an environment's policy, and
/// environments of `lem.env.local` whose processes run in their sandbox (and an agent's tighter one).
module Lem.Environments.Tests.SandboxTests

open System
open System.IO
open System.Threading
open Expecto
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Environments
open Lem.Environments.Tests.Conformance
open Lem.Environments.Tests.Local
open Lem.Ext.EnvLocal
open Lem.Machines.Host
open Lem.Sdk
open Lem.Store
open Lem.Components

let private subjects () : SandboxConformance.Subject list =
    sandboxes ()
    |> List.map (fun contributed ->
        {
            Name = contributed.Value.Id
            Driver = contributed.Value
            Extension = contributed.Env
            Required =
                contributed.Value.Id = SandboxDrivers.NoSandbox
                || (SandboxConformance.required ()
                    && List.contains SandboxConformance.target.Os contributed.Value.Platforms)
        })

[<Tests>]
let conformance =
    testList "sandbox drivers" (subjects () |> List.map SandboxConformance.tests)

let private drivers () = sandboxes () |> List.map _.Value

let private find (id: string) =
    drivers () |> List.find (fun d -> d.Id = id)

let private chosen (result: Result<SandboxChoice, string>) : string =
    match result with
    | Ok(SandboxChoice.Required d) -> $"required {d.Id}"
    | Ok(SandboxChoice.Preferred d) -> $"preferred {d.Id}"
    | Ok SandboxChoice.Off -> "off"
    | Ok(SandboxChoice.Unconfined _) -> "unconfined"
    | Error _ -> "refused"

let private named (sandbox: string option) =
    { EnvSpec.create "dev" "local" with
        Sandbox = sandbox
    }

let private layout: EnvLayout =
    EnvLayout.create
        {
            Target = TargetTriple.ofRid "linux-x64" |> Option.get
            DataDir = "/home/u/.lem"
            SameHost = true
        }
        {
            Id = "e1"
            Provider = "local"
            Workspace = "/src/app"
            Home = "/home/u/.lem/environments/e1"
            Data = Map.empty
        }

[<Tests>]
let choosing =
    testList
        "choosing a sandbox"
        [
            test "auto picks the first driver that confines on the OS, else none" {
                let all = drivers ()

                Expect.equal
                    (chosen (EnvSandbox.choose "auto" (named None) Os.Linux all))
                    "preferred bubblewrap"
                    "Linux"

                Expect.equal (chosen (EnvSandbox.choose "auto" (named None) Os.MacOs all)) "preferred seatbelt" "macOS"
                Expect.equal (chosen (EnvSandbox.choose "auto" (named None) Os.Windows all)) "unconfined" "Windows"

                match EnvSandbox.choose "auto" (named None) Os.Windows all with
                | Ok(SandboxChoice.Unconfined reason) -> Expect.stringContains reason "T511" "Windows says why"
                | other -> failtest $"{other}"
            }

            test "a spec cannot turn the sandbox off; only the host can" {
                let all = drivers ()

                Expect.equal
                    (chosen (EnvSandbox.choose "auto" (named (Some "none")) Os.Linux all))
                    "refused"
                    "a spec's none"

                Expect.equal
                    (chosen (EnvSandbox.choose "auto" (named (Some "none")) Os.Windows all))
                    "unconfined"
                    "none where nothing confines anyway"

                Expect.equal (chosen (EnvSandbox.choose "none" (named None) Os.Linux all)) "off" "the host's none"
                Expect.equal (chosen (EnvSandbox.choose "none" (named (Some "none")) Os.Linux all)) "off" "both"
            }

            test "the sandbox is opt-in: sandbox.driver is none unless the host's config or command line say otherwise" {
                Expect.equal SandboxSlots.driver.Default "none" "off by default"
                Expect.isTrue SandboxSlots.driver.Privileged "a project cannot turn it on or off"

                let all = drivers ()

                for os in [ Os.Linux; Os.MacOs; Os.Windows ] do
                    Expect.equal
                        (chosen (EnvSandbox.choose SandboxSlots.driver.Default (named None) os all))
                        "off"
                        $"off on {os}, with nothing to warn about"
            }

            test "a spec can always ask for a confining driver, which is then required" {
                let all = drivers ()

                Expect.equal
                    (chosen (EnvSandbox.choose "none" (named (Some "bubblewrap")) Os.Linux all))
                    "required bubblewrap"
                    "tighter than the host"

                Expect.equal
                    (chosen (EnvSandbox.choose "auto" (named (Some "bubblewrap")) Os.Linux all))
                    "required bubblewrap"
                    "named"

                Expect.equal
                    (chosen (EnvSandbox.choose "auto" (named (Some "bubblewrap")) Os.MacOs all))
                    "refused"
                    "not on its OS"

                Expect.equal
                    (chosen (EnvSandbox.choose "auto" (named (Some "nsjail")) Os.Linux all))
                    "refused"
                    "not in effect"
            }

            test "a host that names a driver requires it everywhere" {
                let all = drivers ()

                Expect.equal
                    (chosen (EnvSandbox.choose "bubblewrap" (named None) Os.Linux all))
                    "required bubblewrap"
                    "given"

                Expect.equal
                    (chosen (EnvSandbox.choose "bubblewrap" (named (Some "none")) Os.Linux all))
                    "refused"
                    "a spec's none"

                Expect.equal
                    (chosen (EnvSandbox.choose "bubblewrap" (named (Some "seatbelt")) Os.Linux all))
                    "refused"
                    "another driver"

                Expect.equal
                    (chosen (EnvSandbox.choose "bubblewrap" (named None) Os.Windows all))
                    "refused"
                    "not on Windows"
            }

            test "an environment's policy" {
                let machine: EnvMachine =
                    {
                        Target = TargetTriple.ofRid "linux-x64" |> Option.get
                        DataDir = "/home/u/.lem"
                        SameHost = true
                    }

                let policy =
                    EnvSandbox.policy
                        layout
                        machine
                        (Some "/home/u")
                        [ "~/.cache/pkg" ]
                        [ "/srv/secret" ]
                        NetworkAccess.Denied

                let access = SandboxPolicy.access policy

                Expect.equal (access "/src/app/x.fs") PathAccess.ReadWrite "the workspace"
                Expect.equal (access "/src/app/.git/hooks/pre-commit") PathAccess.ReadOnly "git's hooks"
                Expect.equal (access "/src/app/.git/config") PathAccess.ReadOnly "git's config"
                Expect.equal (access "/src/app/.git/HEAD") PathAccess.ReadWrite "the rest of .git"

                Expect.equal
                    (access $"/src/app/{Product.projectDirName}/agents/x.md")
                    PathAccess.ReadOnly
                    "the project's directory"

                Expect.equal (access "/home/u/.lem/environments/e1/owned/k-1/home") PathAccess.ReadWrite "owned"
                Expect.equal (access "/home/u/.lem/environments/e1/tmp/x") PathAccess.ReadWrite "temporary files"

                Expect.equal
                    (access "/home/u/.lem/environments/e1/cache/bun/x")
                    PathAccess.ReadWrite
                    "the tools' caches"

                Expect.equal (access "/home/u/.lem/environments/e1/envd/blobs") PathAccess.NoAccess "envd's state"
                Expect.equal (access "/home/u/.lem/environments/e1/assets/kernel.ts") PathAccess.ReadOnly "assets"
                Expect.equal (access "/home/u/.lem/runtimes/bun/bin/bun") PathAccess.ReadOnly "components"
                Expect.equal (access "/home/u/.lem/credentials/credentials.json") PathAccess.NoAccess "credentials"
                Expect.equal (access "/home/u/.ssh/id_ed25519") PathAccess.NoAccess "ssh keys"
                Expect.equal (access "/home/u/.aws/credentials") PathAccess.NoAccess "cloud credentials"
                Expect.equal (access "/run/user/1000/bus") PathAccess.NoAccess "the session bus"
                Expect.equal (access "/home/u/.cache/pkg/a") PathAccess.ReadWrite "the host's writable"
                Expect.equal (access "/srv/secret/x") PathAccess.NoAccess "the host's denied"
                Expect.equal (access "/home/u/notes.txt") PathAccess.ReadOnly "the rest of the home"
                Expect.equal (access "/usr/bin/git") PathAccess.ReadOnly "the system"
                Expect.equal policy.Temp (Some "/home/u/.lem/environments/e1/tmp") "TMPDIR"
                Expect.equal policy.Network NetworkAccess.Denied "network"

                let reviewer = SandboxPolicy.tighten SandboxOverrides.readOnly policy

                Expect.equal
                    (SandboxPolicy.access reviewer "/src/app/x.fs")
                    PathAccess.ReadOnly
                    "a reviewer's workspace"

                Expect.equal
                    (SandboxPolicy.access reviewer "/home/u/.lem/environments/e1/owned/k-1/home")
                    PathAccess.ReadWrite
                    "a reviewer's kernel still writes its own directories"
            }
        ]

let private newLog () =
    EnvLog.typed (InMemoryEventLog<Payload>().Log)

/// Creates an environment with a host whose variants have these selections, runs the body on it,
/// and destroys it.
let private withEnvironment
    (selections: (string * Json) list)
    (change: EnvSpec -> EnvSpec)
    (body: Result<EnvRecord, EnvError> -> Envs -> unit)
    =
    let dataDir = Scratch.directory ()
    let host = startWith selections (settings dataDir) (newLog ())

    try
        let envs = EnvsHost.envs host

        let created =
            wait (envs.Create (change (spec TransportKind.InProcess)) CancellationToken.None)

        body created envs

        match created with
        | Ok record -> wait (envs.Destroy record.Id CancellationToken.None) |> ignore
        | Error(EnvError.NotReady record) -> wait (envs.Destroy record.Id CancellationToken.None) |> ignore
        | Error _ -> ()
    finally
        wait (EnvsHost.stop host)

/// The host opts in to the sandbox (T137: off by default).
let private auto = [ "sandbox.driver", Json.String SandboxSlots.Auto ]

let private confining () =
    drivers ()
    |> List.filter (fun d -> d.Confines && List.contains SandboxConformance.target.Os d.Platforms)

let private shellRun (handle: EnvHandle) (script: string) : Output =
    match
        wait (
            handle.Client.Shell.Run
                (Command.script script |> Command.inDir handle.Layout.Workspace)
                CancellationToken.None
        )
    with
    | Ok output -> output
    | Error e -> failtest $"{e}"

[<Tests>]
let environments =
    testSequenced
    <| testList
        "sandboxed environments"
        [
            test "by default environments run unsandboxed, quietly: the sandbox is opt-in" {
                for selections in [ []; [ "sandbox.driver", Json.String "none" ] ] do
                    withEnvironment selections id (fun created envs ->
                        match created with
                        | Ok record ->
                            let sandbox = record.Sandbox |> Option.get
                            Expect.equal (sandbox.Driver, sandbox.Confines) ("none", false) "none"
                            Expect.isEmpty sandbox.Notes "nothing to explain"
                            Expect.isEmpty (Envs.warnings record) "no warning"
                            Expect.equal (Envs.sandboxLabel sandbox) "off" "clients say off"

                            let handle =
                                wait (envs.Open record.Id CancellationToken.None)
                                |> Result.toOption
                                |> Option.get

                            Expect.isEmpty handle.Sandbox.Defaults "no cache variables: processes run as they are"
                        | Error e -> failtest (string e))
            }

            test "auto confines with this OS's driver where it can, and says why where it cannot" {
                withEnvironment auto id (fun created envs ->
                    match created with
                    | Error e -> failtest (string e)
                    | Ok record ->
                        let sandbox = record.Sandbox |> Option.get

                        match confining () with
                        | [] ->
                            Expect.equal sandbox.Driver "none" "nothing confines here"
                            Expect.equal (Envs.warnings record).Length 1 "the unsandboxed warning"
                            Expect.equal (Envs.sandboxLabel sandbox) "off" "off"

                            if OperatingSystem.IsWindows() then
                                Expect.stringContains (String.Join(" ", sandbox.Notes)) "Windows" "Windows says why"
                        | driver :: _ when sandbox.Confines ->
                            Expect.equal sandbox.Driver driver.Id "the OS's driver"
                            Expect.isEmpty (Envs.warnings record) "no warning"
                            Expect.equal (Envs.sandboxLabel sandbox) driver.Id "clients name the driver"
                        | driver :: _ ->
                            if SandboxConformance.required () then
                                failtest $"{driver.Id} must confine here: {sandbox.Notes}"

                            Expect.stringContains
                                (String.Join(" ", sandbox.Notes))
                                driver.Id
                                "says why the driver could not"

                            match Envs.warnings record with
                            | [ warning ] -> Expect.stringContains warning driver.Id "the warning says why"
                            | other -> failtest $"one warning: {other}"

                        let handle =
                            wait (envs.Open record.Id CancellationToken.None)
                            |> Result.toOption
                            |> Option.get

                        Expect.equal handle.Sandbox.Info sandbox "the handle's sandbox is the record's")
            }

            test "processes of a sandboxed environment run in its sandbox, an agent's in a tighter one" {
                withEnvironment auto id (fun created envs ->
                    match created with
                    | Error e -> failtest (string e)
                    | Ok record when not (record.Sandbox |> Option.exists _.Confines) ->
                        skiptest "nothing confines processes here"
                    | Ok record ->
                        let handle =
                            wait (envs.Open record.Id CancellationToken.None)
                            |> Result.toOption
                            |> Option.get

                        let outside = Path.Combine(Scratch.directory (), "x.txt")

                        let output =
                            shellRun
                                handle
                                $"echo w > in.txt; echo x > '{outside}' 2>/dev/null; echo \"$TMPDIR\"; echo \"$XDG_CACHE_HOME\"; mkdir -p \"$BUN_INSTALL_CACHE_DIR\" && echo cached"

                        Expect.equal output.ExitCode 0 $"the command ran: {Output.stderrText output}"

                        Expect.isTrue
                            (File.Exists(Path.Combine(handle.Layout.Workspace, "in.txt")))
                            "the workspace is writable"

                        Expect.isFalse (File.Exists outside) "outside is not"

                        Expect.equal
                            ((Output.stdoutText output).Trim().Split('\n') |> List.ofArray)
                            [ handle.Layout.Temp; handle.Layout.Cache; "cached" ]
                            "TMPDIR, and the tools' caches in the environment's cache directory"

                        let reviewer = EnvHandle.attenuate SandboxOverrides.readOnly handle
                        let output = shellRun reviewer "echo r > ro.txt 2>/dev/null; cat hello.txt"
                        Expect.equal ((Output.stdoutText output).Trim()) "hello" "the reviewer reads"

                        Expect.isFalse
                            (File.Exists(Path.Combine(handle.Layout.Workspace, "ro.txt")))
                            "and cannot write"

                        let output = shellRun handle "echo again > in.txt && echo ok"

                        Expect.equal
                            ((Output.stdoutText output).Trim())
                            "ok"
                            "the environment's own sandbox is unchanged")
            }

            test "an install script runs in its environment's sandbox, writing only the install's staging directory" {
                withEnvironment auto id (fun created envs ->
                    match created with
                    | Error e -> failtest (string e)
                    | Ok record when not (record.Sandbox |> Option.exists _.Confines) ->
                        skiptest "nothing confines processes here"
                    | Ok record ->
                        let handle =
                            wait (envs.Open record.Id CancellationToken.None)
                            |> Result.toOption
                            |> Option.get

                        let staging = Path.Combine(Scratch.directory (), "staging")
                        Directory.CreateDirectory staging |> ignore
                        let outside = Path.Combine(Scratch.directory (), "outside.txt")

                        let request: ConfineRequest =
                            {
                                Command =
                                    Command.script $"echo in > in.txt; echo x > '{outside}' 2>/dev/null; exit 0"
                                    |> Command.inDir staging
                                Writable = staging
                                Network = false
                                Holder = "environment:" + record.Id
                                Required = true
                            }

                        match wait (ScriptSandboxes.confine handle.Sandbox request CancellationToken.None) with
                        | Error e -> failtest e
                        | Ok confined ->
                            match wait (handle.Sandbox.Unsandboxed.Shell.Run confined CancellationToken.None) with
                            | Ok output -> Expect.equal output.ExitCode 0 $"it ran: {Output.stderrText output}"
                            | Error e -> failtest (string e)

                        Expect.isTrue (File.Exists(Path.Combine(staging, "in.txt"))) "staging is writable"
                        Expect.isFalse (File.Exists outside) "nothing else is"

                        Expect.isFalse
                            (File.Exists(Path.Combine(handle.Layout.Workspace, "in.txt")))
                            "not even the workspace")
            }

            test
                "where nothing confines, an install script is refused, saying how to allow it; a package manager runs as it is" {
                withEnvironment [] id (fun created envs ->
                    match created with
                    | Error e -> failtest (string e)
                    | Ok record ->
                        let handle =
                            wait (envs.Open record.Id CancellationToken.None)
                            |> Result.toOption
                            |> Option.get

                        let request: ConfineRequest =
                            {
                                Command = Command.script "exit 0"
                                Writable = Scratch.directory ()
                                Network = true
                                Holder = "environment:" + record.Id
                                Required = true
                            }

                        match wait (ScriptSandboxes.confine handle.Sandbox request CancellationToken.None) with
                        | Error e -> Expect.stringContains e "sandbox.driver" "how to allow it"
                        | Ok _ -> failtest "a script ran unconfined"

                        match
                            wait (
                                ScriptSandboxes.confine
                                    handle.Sandbox
                                    { request with Required = false }
                                    CancellationToken.None
                            )
                        with
                        | Ok command -> Expect.equal command request.Command "as it is"
                        | Error e -> failtest e

                        let sandboxes = ScriptSandboxes()
                        sandboxes.Register(request.Holder, handle.Sandbox)
                        Expect.isSome (sandboxes.TryFind request.Holder) "registered while its components install"
                        sandboxes.Remove request.Holder
                        Expect.isNone (sandboxes.TryFind request.Holder) "and no longer after")
            }

            test "a spec cannot turn off the sandbox the host gives" {
                withEnvironment auto (fun s -> { s with Sandbox = Some "none" }) (fun created _ ->
                    match confining (), created with
                    | [], Ok record ->
                        Expect.equal (record.Sandbox |> Option.map _.Driver) (Some "none") "nothing confines here"
                    | _ :: _, Error(EnvError.NotReady record) ->
                        Expect.equal record.Phase Phase.Failed "failed"

                        Expect.stringContains
                            (record.Reason |> Option.defaultValue "")
                            "sandbox.driver"
                            "only the host can"
                    | _, other -> failtest $"{other}")
            }

            test "no network needs a sandbox that confines" {
                withEnvironment [] (fun s -> { s with Network = Some "none" }) (fun created _ ->
                    match created with
                    | Error(EnvError.NotReady record) ->
                        let reason = record.Reason |> Option.defaultValue ""
                        Expect.stringContains reason "network" "why"
                        Expect.stringContains reason "sandbox.driver" "what turns the sandbox on"
                    | other -> failtest $"{other}")
            }

            test "a driver the host requires fails the environment where it cannot run, never falls back" {
                let elsewhere =
                    if OperatingSystem.IsMacOS() then
                        "bubblewrap"
                    else
                        "seatbelt"

                withEnvironment [ "sandbox.driver", Json.String elsewhere ] id (fun created _ ->
                    match created with
                    | Error(EnvError.NotReady record) ->
                        Expect.equal record.Phase Phase.Failed "failed"
                        Expect.stringContains (record.Reason |> Option.defaultValue "") elsewhere "why"
                    | other -> failtest $"{other}")
            }

            test "a spec's driver that is not in effect is refused before anything is created" {
                withEnvironment [] (fun s -> { s with Sandbox = Some "nsjail" }) (fun created envs ->
                    match created with
                    | Error(EnvError.Invalid issues) ->
                        Expect.equal
                            (issues |> List.map (fun i -> JsonPath.render i.Path))
                            [ "$.sandbox" ]
                            "the spec's sandbox"

                        Expect.isEmpty (wait (envs.List CancellationToken.None)) "nothing was created"
                    | other -> failtest $"{other}")
            }

            test "readied events record the sandbox, and read back" {
                let event =
                    EnvEvent.Readied
                        {
                            Id = "a"
                            Attempt = 1
                            Components = []
                            Sandbox =
                                Some
                                    {
                                        Driver = "none"
                                        Confines = false
                                        Notes = [ "the host turned sandboxing off (sandbox.driver = none)" ]
                                    }
                        }

                let json = Codec.encode Lifecycle.event event

                Expect.equal
                    (Json.serializeCanonical json)
                    """{"attempt":1,"components":[],"id":"a","kind":"readied","sandbox":{"confines":false,"driver":"none","notes":["the host turned sandboxing off (sandbox.driver = none)"]}}"""
                    "the JSON"

                Expect.equal (Codec.decode Lifecycle.event json) (Ok event) "round trip"

                match
                    Codec.decode
                        Lifecycle.event
                        (Json.parse """{"attempt":1,"id":"a","kind":"readied"}"""
                         |> Result.toOption
                         |> Option.get)
                with
                | Ok(EnvEvent.Readied readied) -> Expect.isNone readied.Sandbox "what version 1 wrote has no sandbox"
                | other -> failtest $"{other}"
            }
        ]
