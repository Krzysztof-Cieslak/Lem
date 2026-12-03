/// The installer conformance suite (v1): what an installer environment (filesystem, install-file
/// operations, fetch, shell, clock) must do with the installer machine on top. The in-memory fakes
/// and the live interpreters on a real disk both pass it. Archives are built in the tests and
/// served by `FakeFetch`; probes "run" files by printing them (`Support.probeShell`).
/// Also compiled into Lem.Components.Live.Tests.
module Lem.Components.Tests.Conformance.InstallerConformance

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Lem.Components
open Lem.Components.Fakes
open Lem.Components.Tests.Support
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Sdk

/// An installer environment under test, with an install root that does not exist yet.
type Fixture =
    {
        Env: InstallerEnv
        Fetch: FakeFetch
        /// The install root: `<Outside>/runtimes`.
        Root: string
        /// The root's parent, where nothing may be written.
        Outside: string
        /// Lets time pass: advances a fake clock, or sleeps a little on a real one.
        Advance: unit -> unit
        Release: unit -> unit
    }

    override this.ToString() = $"Fixture({this.Root})"

/// The process crashed while it unpacked.
type SimulatedCrash() =
    inherit Exception("simulated crash")

/// One installer (an actor on its own log) in a fixture.
type private Installer
    (fixture: Fixture, name: string, approve: InstallSpec -> ApprovalAnswer, log: InMemoryEventLog<InstallerEvent>) =
    let approvals = ResizeArray<string>()
    let mutable next = 0

    let mutable settings: InstallerSettings<InstallerEnv> =
        { InstallerSettings.create fixture.Root name (fun request _ ->
              lock approvals (fun () -> approvals.Add request.Spec.Key.Name)
              Task.FromResult(approve request.Spec)) with
            RetryDelay = TimeSpan.FromSeconds 1.0
            LockTimeout = TimeSpan.FromMinutes 5.0
        }

    new(fixture, name) =
        Installer(fixture, name, (fun _ -> ApprovalAnswer.Approved "tester"), InMemoryEventLog<InstallerEvent>())

    member _.Log = log
    member _.Settings = settings

    /// Where `system` methods look for programs (set before `Start`).
    member _.SystemPath
        with set (dirs: string list) = settings <- { settings with SystemPath = dirs }

    /// Whether install scripts run (set before `Start`).
    member _.Scripts
        with set (policy: ScriptPolicy<InstallerEnv>) = settings <- { settings with Scripts = policy }

    member _.Approvals = lock approvals (fun () -> List.ofSeq approvals)

    member _.Start(env: InstallerEnv) : ComponentInstaller.Installer =
        runIn env (ComponentInstaller.start settings log.Log)

    member _.Key() =
        next <- next + 1
        $"{name}-{next}"

    member _.Events: string list =
        log.Events(ComponentInstaller.stream name)
        |> List.map (fun recorded ->
            match recorded.Event with
            | InstallerEvent.Requested _ -> "requested"
            | InstallerEvent.Held _ -> "held"
            | InstallerEvent.Found _ -> "found"
            | InstallerEvent.Missing _ -> "missing"
            | InstallerEvent.ApprovalRequested _ -> "approval-requested"
            | InstallerEvent.Approved _ -> "approved"
            | InstallerEvent.Fetched _ -> "fetched"
            | InstallerEvent.Installed _ -> "installed"
            | InstallerEvent.Failed(_, step, _) -> $"failed while {step}"
            | InstallerEvent.PruneStarted _ -> "prune-started"
            | InstallerEvent.Pruned _ -> "pruned")

/// Waits for a task, letting the fixture's time pass while it waits.
let private await (fixture: Fixture) (task: Task<'T>) : 'T =
    let deadline = DateTime.UtcNow.AddMinutes 2.0

    while not task.IsCompleted && DateTime.UtcNow < deadline do
        fixture.Advance()

    if not task.IsCompleted then
        failtest "the installer did not finish"

    task.GetAwaiter().GetResult()

let private ensure
    (fixture: Fixture)
    (installer: Installer)
    (actor: ComponentInstaller.Installer)
    (holder: string)
    (spec: InstallSpec)
    =
    await fixture (Eff.run fixture.Env (ComponentInstaller.ensure actor (installer.Key()) holder spec))

let private send
    (fixture: Fixture)
    (installer: Installer)
    (actor: ComponentInstaller.Installer)
    (command: InstallerCommand)
    =
    await fixture (Eff.run fixture.Env (ComponentInstaller.send actor (installer.Key()) command))

/// Sends `Prune` and waits for its round to end; returns what it removed.
let private prune (fixture: Fixture) (installer: Installer) (actor: ComponentInstaller.Installer) : string list =
    match send fixture installer actor InstallerCommand.Prune with
    | Outcome.Accepted _ -> ()
    | other -> failtest $"prune: {other}"

    let rec wait (tries: int) =
        match (Actor.snapshot actor).State.Pruning with
        | None -> ()
        | Some _ when tries > 0 ->
            fixture.Advance()
            wait (tries - 1)
        | Some _ -> failtest "the prune did not finish"

    wait 10_000

    installer.Log.Events(ComponentInstaller.stream (installer.Settings.Name))
    |> List.choose (fun r ->
        match r.Event with
        | InstallerEvent.Pruned(_, removed) -> Some removed
        | _ -> None)
    |> List.last

let private ok (result: Result<'T, ComponentError>) : 'T =
    match result with
    | Ok value -> value
    | Error e -> failtest $"expected success, got {e}"

let private failure (result: Result<InstalledInfo, ComponentError>) : InstallFailure =
    match result with
    | Error(InstallFailed(_, failure)) -> failure
    | other -> failtest $"expected an install failure, got {other}"

let private tree (fixture: Fixture) (dir: string) = listTree fixture.Env.FsRead dir

let private exists (fixture: Fixture) (path: string) =
    match (fixture.Env.FsRead.Stat path CancellationToken.None).GetAwaiter().GetResult() with
    | Ok _ -> true
    | Error _ -> false

/// What the root's working directories hold: they must be empty between installs.
let private leftovers (fixture: Fixture) =
    [ ".staging"; ".downloads"; ".trash" ]
    |> List.collect (fun dir ->
        tree fixture (Path.Combine(fixture.Root, dir))
        |> List.map (fun f -> dir + "/" + f))

let private serveTool (fixture: Fixture) (version: string) : InstallSpec =
    let archive = toolArchive version
    fixture.Fetch.Serve(toolUrl version, archive)
    specOf target (toolComponent version archive)

/// A component whose archive is these entries, packed as tar.gz.
let private serveBad (fixture: Fixture) (name: string) (entries: ArchiveItem list) : InstallSpec =
    let archive = tarGz entries
    let url = $"https://example.test/bad/{name}.tar.gz"
    fixture.Fetch.Serve(url, archive)

    specOf
        target
        (Component.create
            "bad"
            (semver "1.0.0")
            [
                {
                    Platforms = []
                    Method =
                        Archive
                            {
                                Url = url
                                Digest = digestOf archive
                                Format = ArchiveFormat.TarGz
                                Strip = 0
                            }
                }
            ])

let private indexUrl = "https://example.test/tool/releases.json"

/// The SHA-512 of bytes, as lowercase hex (`releaseIndex` writes it in capitals, as .NET's index does).
let private sha512Hex (bytes: byte array) : string =
    Convert.ToHexString(Security.Cryptography.SHA512.HashData bytes).ToLowerInvariant()

/// A release index shaped like .NET's: releases, each with files (rid, name, url, hash).
let private releaseIndex (files: (string * string * string) list) : byte array =
    let file (rid: string, url: string, hash: string) =
        Lem.Contracts.Json.Object
            [
                "rid", Lem.Contracts.Json.String rid
                "name", Lem.Contracts.Json.String "tool.tar.gz"
                "url", Lem.Contracts.Json.String url
                "hash", Lem.Contracts.Json.String(hash.ToUpperInvariant())
            ]

    let index =
        Lem.Contracts.Json.Object
            [
                "releases",
                Lem.Contracts.Json.Array
                    [
                        Lem.Contracts.Json.Object
                            [
                                "release-version", Lem.Contracts.Json.String "1.2.3"
                                "files", Lem.Contracts.Json.Array(files |> List.map file)
                            ]
                    ]
            ]

    Text.Encoding.UTF8.GetBytes(Lem.Contracts.Json.serializeIndented index)

let private indexMethod (select: string) : ReleaseIndexSpec =
    {
        Index = indexUrl
        Select = select
        UrlField = "url"
        DigestField = "hash"
        Algorithm = DigestAlgorithm.Sha512
        Format = ArchiveFormat.TarGz
        Strip = 1
        Trust = IndexTrust.VendorIndex
        Digest = None
    }

/// The tool, installed from the release index.
let private indexSpec (method: ReleaseIndexSpec) : InstallSpec =
    let tool = toolComponent "1.2.3" [||]

    specOf
        target
        { tool with
            Methods =
                [
                    {
                        Platforms = []
                        Method = ReleaseIndex method
                    }
                ]
        }

/// Git, from the system.
let private systemSpec (constraint': string) : InstallSpec =
    InstallSpec.create
        "git"
        (semver "2.40.0")
        target
        (InstallMethod.System
            {
                Probe = [ "git"; "--version" ]
                Constraint = constraint'
            })
        { Executables = [] }

/// Puts a program (which "prints" its content when the shell runs it) in a directory outside the
/// install root, and gives the directory.
let private systemProgram (fixture: Fixture) (name: string) (prints: string) : string =
    let bin = Path.Combine(fixture.Outside, "system-" + name, "bin")

    let wait (task: Task<Result<unit, FsError>>) =
        match task.GetAwaiter().GetResult() with
        | Ok() -> ()
        | Error e -> failtest $"{e}"

    wait (fixture.Env.Fs.CreateDirectory bin CancellationToken.None)

    wait (
        fixture.Env.Fs.WriteFile (Path.Combine(bin, name)) (Text.Encoding.UTF8.GetBytes prints) CancellationToken.None
    )

    bin

/// Confines nothing, but records what it was asked to confine.
let private recordingConfinement () : ResizeArray<ConfineRequest> * ScriptPolicy<InstallerEnv> =
    let requests = ResizeArray<ConfineRequest>()

    requests,
    ScriptsConfined(fun request _ ->
        lock requests (fun () -> requests.Add request)
        Task.FromResult(Ok request.Command))

let private scriptUrl = "https://example.test/tool/install.sh"

/// The tool, installed by a script with these lines (served at `scriptUrl`), run by `sh`.
let private serveScript (fixture: Fixture) (lines: string list) : InstallSpec =
    let script = Text.Encoding.UTF8.GetBytes(String.Join("\n", lines))
    fixture.Fetch.Serve(scriptUrl, script)
    let tool = toolComponent "1.2.3" [||]

    specOf
        target
        { tool with
            Methods =
                [
                    {
                        Platforms = []
                        Method =
                            Script
                                {
                                    Url = scriptUrl
                                    Digest = digestOf script
                                    Runner = "sh"
                                    Args = [ "${script}" ]
                                }
                    }
                ]
        }

/// What a script that installs the tool writes.
let private toolScript = [ "write bin/tool tool 1.2.3"; "write README read me" ]

/// A package manager component, `pm`, whose program writes what it is told (`Support.installShell`).
let private serveManager (fixture: Fixture) : Component =
    let archive = tarGz [ Dir "pm"; Dir "pm/bin"; File("pm/bin/pm", "manager", true) ]

    let url = "https://example.test/pm/pm.tar.gz"
    fixture.Fetch.Serve(url, archive)

    { Component.create
          "pm"
          (semver "1.0.0")
          [
              {
                  Platforms = []
                  Method =
                      Archive
                          {
                              Url = url
                              Digest = digestOf archive
                              Format = ArchiveFormat.TarGz
                              Strip = 1
                          }
              }
          ] with
        Layout = { Executables = [ "bin/pm" ] }
        Exports = { Bin = [ "pm", "bin/pm" ]; Env = [] }
    }

/// The tool, installed by `pm`.
let private packaged (dependsOnManager: bool) : Component =
    let tool = toolComponent "1.2.3" [||]

    { tool with
        Methods =
            [
                {
                    Platforms = []
                    Method =
                        Package
                            {
                                Manager = { Id = "pm"; Version = "1" }
                                Spec = "tool 1.2.3"
                                Bin = None
                                Args = [ "${dir}"; "bin/tool"; "${spec}" ]
                            }
                }
            ]
        DependsOn =
            if dependsOnManager then
                [ { Id = "pm"; Version = "1" } ]
            else
                []
    }

/// Tests that the environments made by `create` (one per test) conform.
let tests (name: string) (create: unit -> Fixture) : Test =
    let test (title: string) (body: Fixture -> unit) =
        testCase title (fun () ->
            let fixture = create ()

            try
                body fixture
            finally
                fixture.Release())

    testList
        $"Installer conformance ({name})"
        [
            test "installs an archive: fetch, verify, stage, probe, activate"
            <| fun fixture ->
                let spec = serveTool fixture "1.2.3"
                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env
                let info = ok (ensure fixture installer actor "h" spec)

                Expect.equal info.Dir (InstallRoot.installDir fixture.Root spec.Key) "the install directory"
                Expect.isFalse info.Reused "installed now"
                Expect.equal info.Files 2 "two files"

                Expect.equal
                    (tree fixture info.Dir)
                    (List.sort [ InstallRoot.receiptName; "README"; "bin/"; "bin/tool" ])
                    "the archive's files, stripped, and the receipt"

                Expect.equal (leftovers fixture) [] "no staging, download or trash left"
                Expect.equal fixture.Fetch.Requests [ toolUrl "1.2.3" ] "one download"
                Expect.equal installer.Approvals [ spec.Key.Name ] "the first install was approved"

                Expect.equal
                    installer.Events
                    [
                        "held"
                        "requested"
                        "missing"
                        "approval-requested"
                        "approved"
                        "fetched"
                        "installed"
                    ]
                    "the journal"

            test "a digest mismatch is rejected, and nothing is installed"
            <| fun fixture ->
                let spec = serveTool fixture "1.2.3"
                fixture.Fetch.Serve(toolUrl "1.2.3", toolArchive "6.6.6")
                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env

                match failure (ensure fixture installer actor "h" spec) with
                | DigestMismatch(expected, actual) ->
                    Expect.equal expected (string (digestOf (toolArchive "1.2.3"))) "the pinned digest"
                    Expect.equal actual (string (digestOf (toolArchive "6.6.6"))) "what was served"
                | other -> failtest $"expected a digest mismatch, got {other}"

                Expect.isFalse (exists fixture (InstallRoot.installDir fixture.Root spec.Key)) "not installed"
                Expect.equal (leftovers fixture) [] "the download is gone"
                Expect.equal fixture.Fetch.Requests [ toolUrl "1.2.3" ] "not retried"

            test "a SHA-512 digest is checked with SHA-512"
            <| fun fixture ->
                let archive = toolArchive "1.2.3"
                fixture.Fetch.Serve(toolUrl "1.2.3", archive)
                let sha512 = DigestHash.ofBytes DigestAlgorithm.Sha512

                let pinned (digest: Digest) =
                    let tool = toolComponent "1.2.3" archive

                    let methods =
                        tool.Methods
                        |> List.map (fun choice ->
                            match choice.Method with
                            | Archive spec ->
                                { choice with
                                    Method = Archive { spec with Digest = digest }
                                }
                            | _ -> choice)

                    specOf target { tool with Methods = methods }

                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env

                match failure (ensure fixture installer actor "h" (pinned (sha512 (toolArchive "6.6.6")))) with
                | DigestMismatch(_, actual) -> Expect.equal actual (string (sha512 archive)) "hashed with SHA-512"
                | other -> failtest $"expected a digest mismatch, got {other}"

                let info = ok (ensure fixture installer actor "h" (pinned (sha512 archive)))
                Expect.equal info.Files 2 "installed"
                Expect.equal (leftovers fixture) [] "no staging, download or trash left"

            test "unsafe archives are rejected, and nothing is written outside the root"
            <| fun fixture ->
                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env

                let cases =
                    [
                        "traversal", [ File("../evil", "x", false) ]
                        "nested-traversal", [ Dir "a"; File("a/../../evil", "x", false) ]
                        "absolute", [ File("/evil", "x", false) ]
                        "device", [ Device "dev" ]
                        "escaping-link", [ Symlink("link", "../../evil") ]
                        "absolute-link", [ Symlink("link", "/etc/passwd") ]
                        "write-through-link", [ Symlink("link", "sub"); File("link/evil", "x", false) ]
                        "windows-name", [ File("aux.txt", "x", false) ]
                        "case-collision", [ File("Tool", "x", false); File("tool", "y", false) ]
                    ]

                for case, entries in cases do
                    let spec = serveBad fixture case entries

                    match failure (ensure fixture installer actor case spec) with
                    | BadArchive _ -> ()
                    | other -> failtest $"{case}: expected a bad archive, got {other}"

                    Expect.isFalse
                        (exists fixture (InstallRoot.installDir fixture.Root spec.Key))
                        $"{case}: not installed"

                    Expect.equal (leftovers fixture) [] $"{case}: staging cleared"

                Expect.isFalse (exists fixture (Path.Combine(fixture.Outside, "evil"))) "nothing outside the root"

            test "a failing probe rolls back, and the active version stays"
            <| fun fixture ->
                let v1 = serveTool fixture "1.0.0"
                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env
                let first = ok (ensure fixture installer actor "h" v1)
                let before = tree fixture first.Dir

                // Version 2's tool says it is version 9.
                let archive =
                    tarGz
                        [
                            File("tool-2.0.0/bin/tool", "tool 9.0.0", true)
                            File("tool-2.0.0/README", "read me", false)
                        ]

                fixture.Fetch.Serve(toolUrl "2.0.0", archive)
                let v2 = specOf target (toolComponent "2.0.0" archive)

                match failure (ensure fixture installer actor "h" v2) with
                | ProbeFailed reason -> Expect.stringContains reason "tool 9.0.0" "what it printed"
                | other -> failtest $"expected a probe failure, got {other}"

                Expect.isFalse (exists fixture (InstallRoot.installDir fixture.Root v2.Key)) "version 2 is not active"
                Expect.equal (tree fixture first.Dir) before "version 1 is untouched"
                Expect.equal (leftovers fixture |> List.filter (fun f -> f.StartsWith ".staging")) [] "staging cleared"

                // A probe that exits with an error fails too.
                let failing = tarGz [ File("tool-3.0.0/bin/tool", "exit 3", true) ]
                fixture.Fetch.Serve(toolUrl "3.0.0", failing)

                match failure (ensure fixture installer actor "h" (specOf target (toolComponent "3.0.0" failing))) with
                | ProbeFailed reason -> Expect.stringContains reason "exited with 3" "the exit code"
                | other -> failtest $"expected a probe failure, got {other}"

            test "a crash mid-install leaves nothing active, and a restart finishes it"
            <| fun fixture ->
                let spec = serveTool fixture "1.2.3"
                let installer = Installer(fixture, "a")

                let crashing =
                    { fixture.Env.InstallFiles with
                        Extract =
                            fun request cancellation ->
                                task {
                                    let! _ = fixture.Env.InstallFiles.Extract request cancellation
                                    return raise (SimulatedCrash())
                                }
                    }

                let crashed =
                    installer.Start
                        { fixture.Env with
                            InstallFiles = crashing
                        }

                match ensure fixture installer crashed "h" spec with
                | Error InstallerStopped -> ()
                | other -> failtest $"expected the installer to stop, got {other}"

                Expect.throwsT<SimulatedCrash> (fun () -> crashed.Completion.GetAwaiter().GetResult()) "it crashed"

                let final = InstallRoot.installDir fixture.Root spec.Key
                Expect.isFalse (exists fixture final) "nothing is active after the crash"

                Expect.isTrue
                    (exists fixture (InstallRoot.staging fixture.Root spec.Key))
                    "the crash left staging behind"

                // A new installer on the same journal picks the install up where it was.
                let restarted = installer.Start fixture.Env
                let info = ok (ensure fixture installer restarted "h" spec)

                Expect.equal info.Dir final "installed"

                Expect.equal
                    (tree fixture final)
                    (List.sort [ InstallRoot.receiptName; "README"; "bin/"; "bin/tool" ])
                    "complete"

                Expect.equal (leftovers fixture) [] "the crash's staging is gone"
                Expect.equal fixture.Fetch.Requests [ toolUrl "1.2.3" ] "the verified archive was reused"
                Expect.equal installer.Approvals [ spec.Key.Name ] "approved once"

            test "installing again is idempotent, and another installer finds the install"
            <| fun fixture ->
                let spec = serveTool fixture "1.2.3"
                let a = Installer(fixture, "a")
                let actorA = a.Start fixture.Env
                let first = ok (ensure fixture a actorA "h" spec)
                let events = a.Events
                let again = ok (ensure fixture a actorA "h" spec)

                Expect.equal again first "the same install"
                Expect.equal a.Events events "nothing new in the journal"

                let b = Installer(fixture, "b")
                let actorB = b.Start fixture.Env
                let found = ok (ensure fixture b actorB "g" spec)

                Expect.equal found.Dir first.Dir "the same directory"
                Expect.isTrue found.Reused "found on disk"
                Expect.equal b.Approvals [] "finding an install needs no approval"
                Expect.equal b.Events [ "held"; "requested"; "found" ] "found"
                Expect.equal fixture.Fetch.Requests [ toolUrl "1.2.3" ] "downloaded once"

            test "an upgrade keeps the old version until it is pruned, and prune keeps what anyone uses"
            <| fun fixture ->
                let v1 = serveTool fixture "1.0.0"
                let v2 = serveTool fixture "2.0.0"
                let a = Installer(fixture, "a")
                let actorA = a.Start fixture.Env
                let b = Installer(fixture, "b")
                let actorB = b.Start fixture.Env

                let old = ok (ensure fixture a actorA "h" v1)
                ok (ensure fixture b actorB "g" v1) |> ignore

                // `h` moves to version 2.
                send fixture a actorA (InstallerCommand.Hold("h", [ v2.Key ])) |> ignore
                let upgraded = ok (ensure fixture a actorA "h" v2)
                Expect.isTrue (exists fixture old.Dir) "version 1 stays until a prune"

                Expect.equal (prune fixture a actorA) [] "b's holder still uses version 1"
                Expect.isTrue (exists fixture old.Dir) "kept"

                send fixture b actorB (InstallerCommand.Hold("g", [])) |> ignore

                Expect.equal (prune fixture a actorA) [ $"tool/{v1.Key.Dir}" ] "version 1 is pruned"
                Expect.isFalse (exists fixture old.Dir) "removed"
                Expect.isTrue (exists fixture upgraded.Dir) "version 2 stays"
                Expect.equal (leftovers fixture) [] "the trash is emptied"

                Expect.isFalse
                    ((Actor.snapshot actorA).State.Installs.ContainsKey v1.Key)
                    "the installer forgets the pruned install"

            test "concurrent installers share one download and one install"
            <| fun fixture ->
                let spec = serveTool fixture "1.2.3"
                let held = fixture.Fetch.Hold(toolUrl "1.2.3")
                let a = Installer(fixture, "a")
                let actorA = a.Start fixture.Env
                let b = Installer(fixture, "b")
                let actorB = b.Start fixture.Env

                let first =
                    Eff.run fixture.Env (ComponentInstaller.ensure actorA (a.Key()) "h" spec)

                let second =
                    Eff.run fixture.Env (ComponentInstaller.ensure actorB (b.Key()) "g" spec)

                // Both are under way; a's download holds the install's lock.
                for _ in 1..20 do
                    fixture.Advance()

                Expect.isFalse first.IsCompleted "a waits for its download"
                Expect.isFalse second.IsCompleted "b waits for a"
                Expect.isFalse held.Task.IsCompleted "still held"
                fixture.Fetch.Release(toolUrl "1.2.3")

                let first = ok (await fixture first)
                let second = ok (await fixture second)

                Expect.equal second.Dir first.Dir "one install"
                Expect.notEqual first.Reused second.Reused "one installed it, the other found it"
                Expect.equal fixture.Fetch.Requests [ toolUrl "1.2.3" ] "one download"
                Expect.equal (leftovers fixture) [] "nothing left over"

            test "installs from a lockfile, dependencies first"
            <| fun fixture ->
                let baseArchive = tarGz [ File("lib/base.txt", "base", false) ]
                fixture.Fetch.Serve("https://example.test/base-1.4.0.tar.gz", baseArchive)

                let baseComponent =
                    Component.create
                        "base"
                        (semver "1.4.0")
                        [
                            {
                                Platforms = [ target ]
                                Method =
                                    Archive
                                        {
                                            Url = "https://example.test/base-${version}.tar.gz"
                                            Digest = digestOf baseArchive
                                            Format = ArchiveFormat.TarGz
                                            Strip = 0
                                        }
                            }
                        ]

                let toolArchive = toolArchive "1.2.3"
                fixture.Fetch.Serve(toolUrl "1.2.3", toolArchive)

                let tool =
                    { toolComponent "1.2.3" toolArchive with
                        DependsOn = [ { Id = "base"; Version = "^1.2" } ]
                    }

                let lockfile =
                    match
                        Planner.plan
                            PlanSettings.defaults
                            [ tool; baseComponent ]
                            [
                                {
                                    Ref = { Id = "tool"; Version = "1" }
                                    By = "test"
                                }
                            ]
                            [ target ]
                    with
                    | Ok lockfile -> lockfile
                    | Error errors -> failtest (errors |> List.map string |> String.concat "; ")

                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env
                let mutable keys = 0

                let components =
                    ComponentInstaller.components actor lockfile target (fun () ->
                        keys <- keys + 1
                        $"components-{keys}")

                let request =
                    {
                        Holder = "extension:acme"
                        Requires = [ { Id = "tool"; Version = ">=1.2" } ]
                    }

                let installed =
                    ok (await fixture (components.Ensure request CancellationToken.None))

                Expect.equal (installed |> List.map (fun c -> c.Id)) [ "base"; "tool" ] "dependencies first"
                let tool = installed |> List.find (fun c -> c.Id = "tool")
                Expect.equal tool.Bin [ "tool", InstallRoot.file tool.Dir "bin/tool" ] "the command's path"
                Expect.equal tool.Env [ "TOOL_HOME", tool.Dir ] "${dir} expanded"

                Expect.equal
                    (Installer.held (Actor.snapshot actor).State |> List.map (fun k -> k.Id))
                    [ "base"; "tool" ]
                    "the holder uses both"

                match
                    await
                        fixture
                        (components.Ensure
                            { request with
                                Requires = [ { Id = "tool"; Version = "^2" } ]
                            }
                            CancellationToken.None)
                with
                | Error(NotLocked reason) -> Expect.stringContains reason "plan it again" "outside the lockfile"
                | other -> failtest $"expected NotLocked, got {other}"

            test "a first install needs approval, and a rejection installs nothing"
            <| fun fixture ->
                let spec = serveTool fixture "1.2.3"

                let installer =
                    Installer(fixture, "a", (fun _ -> ApprovalAnswer.Rejected "not now"), InMemoryEventLog())

                let actor = installer.Start fixture.Env

                match failure (ensure fixture installer actor "h" spec) with
                | Denied reason -> Expect.equal reason "not now" "the reason"
                | other -> failtest $"expected a denial, got {other}"

                Expect.equal fixture.Fetch.Requests [] "nothing downloaded"
                Expect.equal installer.Approvals [ spec.Key.Name ] "asked"

            test "transient download failures are retried, others are not"
            <| fun fixture ->
                let spec = serveTool fixture "1.2.3"
                fixture.Fetch.FailNext(toolUrl "1.2.3", Network(toolUrl "1.2.3", "reset"))
                fixture.Fetch.FailNext(toolUrl "1.2.3", HttpStatus(toolUrl "1.2.3", 503))
                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env
                ok (ensure fixture installer actor "h" spec) |> ignore
                Expect.equal fixture.Fetch.Requests.Length 3 "two retries"

                let other = serveTool fixture "2.0.0"
                fixture.Fetch.FailNext(toolUrl "2.0.0", HttpStatus(toolUrl "2.0.0", 404))

                match failure (ensure fixture installer actor "h" other) with
                | DownloadFailed reason -> Expect.stringContains reason "404" "the status"
                | other -> failtest $"expected a download failure, got {other}"

                Expect.equal fixture.Fetch.Requests.Length 4 "not retried"

            test "the custom method is refused with a clear error"
            <| fun fixture ->
                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env

                let spec =
                    InstallSpec.create
                        "scripted"
                        (semver "2.0.0")
                        target
                        (InstallMethod.Custom { Extension = "acme.installer" })
                        { Executables = [] }

                match ensure fixture installer actor "h" spec with
                | Error(Refused reason) ->
                    Expect.stringContains reason "an extension installs it" "says who installs it"
                | other -> failtest $"expected a refusal, got {other}"

            test "a release index gives the archive: picked by the selector, checked against the index's digest"
            <| fun fixture ->
                let archive = toolArchive "1.2.3"
                fixture.Fetch.Serve(toolUrl "1.2.3", archive)
                fixture.Fetch.Serve(indexUrl, releaseIndex [ "linux-x64", toolUrl "1.2.3", sha512Hex archive ])
                let spec = indexSpec (indexMethod "releases[*].files[rid=linux-x64][name$=.tar.gz]")
                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env
                let info = ok (ensure fixture installer actor "h" spec)

                Expect.isTrue (exists fixture (Path.Combine(info.Dir, "bin", "tool"))) "unpacked"
                Expect.equal fixture.Fetch.Requests [ indexUrl; toolUrl "1.2.3" ] "the index, then the archive"
                Expect.equal installer.Approvals [ spec.Key.Name ] "a first install is a grant"
                Expect.equal (leftovers fixture) [] "the index is not kept"

            test "a release index's archive must match the index's digest; a pinned digest must match the index's"
            <| fun fixture ->
                let archive = toolArchive "1.2.3"
                let wrong = sha512Hex [| 1uy; 2uy |]
                fixture.Fetch.Serve(toolUrl "1.2.3", archive)
                fixture.Fetch.Serve(indexUrl, releaseIndex [ "linux-x64", toolUrl "1.2.3", wrong ])
                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env

                match
                    failure (
                        ensure fixture installer actor "h" (indexSpec (indexMethod "releases[*].files[rid=linux-x64]"))
                    )
                with
                | DigestMismatch(expected, _) -> Expect.stringContains expected wrong "the index's digest"
                | other -> failtest $"expected a digest mismatch, got {other}"

                Expect.equal (leftovers fixture) [] "nothing left behind"

                let pinned =
                    { indexMethod "releases[*].files[rid=linux-x64]" with
                        Trust = IndexTrust.Pinned
                        Digest = Some(Digest.Sha512(sha512Hex archive))
                    }

                let requests = fixture.Fetch.Requests.Length

                match failure (ensure fixture installer actor "h2" (indexSpec pinned)) with
                | DownloadFailed reason -> Expect.stringContains reason "pinned" "the index disagrees with the pin"
                | other -> failtest $"expected a download failure, got {other}"

                Expect.equal fixture.Fetch.Requests.Length (requests + 1) "only the index was fetched"

            test "a release index with no entry, or several, for the selector installs nothing"
            <| fun fixture ->
                let archive = toolArchive "1.2.3"
                fixture.Fetch.Serve(toolUrl "1.2.3", archive)

                fixture.Fetch.Serve(
                    indexUrl,
                    releaseIndex
                        [
                            "linux-x64", toolUrl "1.2.3", sha512Hex archive
                            "linux-x64", toolUrl "1.2.3" + "?mirror", sha512Hex archive
                        ]
                )

                let installer = Installer(fixture, "a")
                let actor = installer.Start fixture.Env

                match
                    failure (
                        ensure fixture installer actor "h" (indexSpec (indexMethod "releases[*].files[rid=win-x64]"))
                    )
                with
                | DownloadFailed reason -> Expect.stringContains reason "nothing in the index" "no entry"
                | other -> failtest $"expected a download failure, got {other}"

                match
                    failure (
                        ensure fixture installer actor "h" (indexSpec (indexMethod "releases[*].files[rid=linux-x64]"))
                    )
                with
                | DownloadFailed reason -> Expect.stringContains reason "2 entries" "several"
                | other -> failtest $"expected a download failure, got {other}"

                Expect.equal (tree fixture (Path.Combine(fixture.Root, "tool"))) [] "nothing installed"

            test "a system program in range is used as it is: nothing installed, no approval"
            <| fun fixture ->
                let bin = systemProgram fixture "git" "git version 2.43.0"
                let installer = Installer(fixture, "a")
                installer.SystemPath <- [ Path.Combine(fixture.Outside, "empty"); bin ]
                let actor = installer.Start fixture.Env
                let info = ok (ensure fixture installer actor "h" (systemSpec ">=2.40 <3"))

                Expect.equal info.Dir bin "the program's directory"
                Expect.equal installer.Approvals [] "reading the system needs no grant"
                Expect.equal fixture.Fetch.Requests [] "nothing downloaded"
                Expect.isFalse (exists fixture (Path.Combine(fixture.Root, "git"))) "nothing installed"

            test "a system program out of range, or none, is not on the system"
            <| fun fixture ->
                let bin = systemProgram fixture "git" "git version 2.30.1"
                let installer = Installer(fixture, "a")
                installer.SystemPath <- [ bin ]
                let actor = installer.Start fixture.Env

                match failure (ensure fixture installer actor "h" (systemSpec ">=2.40")) with
                | NotOnSystem reason -> Expect.stringContains reason "2.30.1, not in >=2.40" "the version found"
                | other -> failtest $"expected not on the system, got {other}"

                let other =
                    InstallSpec.create
                        "hg"
                        (semver "6.0.0")
                        target
                        (InstallMethod.System
                            {
                                Probe = [ "hg"; "--version" ]
                                Constraint = "6"
                            })
                        { Executables = [] }

                match failure (ensure fixture installer actor "h" other) with
                | NotOnSystem reason -> Expect.stringContains reason "no hg in the 1 directories" "not found"
                | other -> failtest $"expected not on the system, got {other}"

                Expect.equal installer.Approvals [] "no grant asked"

            test "a component the system lacks is installed by the method its definition lists next"
            <| fun fixture ->
                let archive = toolArchive "1.2.3"
                fixture.Fetch.Serve(toolUrl "1.2.3", archive)
                let plain = toolComponent "1.2.3" archive

                let tool =
                    { plain with
                        Methods =
                            {
                                Platforms = []
                                Method =
                                    System
                                        {
                                            Probe = [ "tool"; "--version" ]
                                            Constraint = "^1.2"
                                        }
                            }
                            :: plain.Methods
                    }

                let lockfile =
                    match
                        Planner.plan
                            PlanSettings.defaults
                            [ tool ]
                            [
                                {
                                    Ref = { Id = "tool"; Version = "1" }
                                    By = "test"
                                }
                            ]
                            [ target ]
                    with
                    | Ok lockfile -> lockfile
                    | Error e -> failtest $"{e}"

                let request =
                    {
                        Holder = "h"
                        Requires = [ { Id = "tool"; Version = "1" } ]
                    }

                // Not on the system: the archive is installed.
                let installer = Installer(fixture, "a")
                installer.SystemPath <- [ Path.Combine(fixture.Outside, "empty") ]
                let actor = installer.Start fixture.Env
                let components = ComponentInstaller.components actor lockfile target installer.Key

                match await fixture (components.Ensure request CancellationToken.None) with
                | Ok [ installed ] ->
                    Expect.stringStarts installed.Dir fixture.Root "installed under the root"
                    Expect.equal installer.Approvals.Length 1 "the install is a grant"
                | other -> failtest $"expected the fallback, got {other}"

                // On the system: it is used instead.
                let bin = systemProgram fixture "tool" "tool 1.2.9"
                let second = Installer(fixture, "b")
                second.SystemPath <- [ bin ]
                let actor = second.Start fixture.Env
                let components = ComponentInstaller.components actor lockfile target second.Key

                match await fixture (components.Ensure request CancellationToken.None) with
                | Ok [ installed ] ->
                    Expect.equal installed.Dir bin "the system's"
                    Expect.equal installer.Approvals.Length 1 "no grant asked again"
                | other -> failtest $"expected the system's, got {other}"

            test "an install script runs confined into staging, and what it leaves is checked, probed and activated"
            <| fun fixture ->
                let spec = serveScript fixture toolScript
                let installer = Installer(fixture, "a")
                let requests, confined = recordingConfinement ()
                installer.Scripts <- confined
                installer.SystemPath <- [ systemProgram fixture "sh" "runner" ]
                let actor = installer.Start fixture.Env
                let info = ok (ensure fixture installer actor "h" spec)

                Expect.isTrue (exists fixture (Path.Combine(info.Dir, "bin", "tool"))) "the script's file"
                Expect.equal installer.Approvals [ spec.Key.Name ] "a first install is a grant"

                match List.ofSeq requests with
                | [ request ] ->
                    Expect.equal request.Writable (InstallRoot.staging fixture.Root spec.Key) "writes only staging"
                | other -> failtest $"expected one confined command, got {other.Length}"

                Expect.equal (leftovers fixture) [] "the script is not kept"

            test "with scripts off, a script install fails saying why, and nothing runs"
            <| fun fixture ->
                let spec = serveScript fixture toolScript
                let installer = Installer(fixture, "a")
                installer.SystemPath <- [ systemProgram fixture "sh" "runner" ]
                let actor = installer.Start fixture.Env

                match failure (ensure fixture installer actor "h" spec) with
                | InstallFailure.Unsupported reason -> Expect.stringContains reason "sandbox" "how to allow them"
                | other -> failtest $"expected a refusal, got {other}"

                Expect.isFalse (exists fixture (Path.Combine(fixture.Root, "tool"))) "nothing installed"
                Expect.equal (leftovers fixture) [] "nothing left behind"

            test "a failing script, or one that leaves out what the component declares, installs nothing"
            <| fun fixture ->
                let installer = Installer(fixture, "a")
                let _, confined = recordingConfinement ()
                installer.Scripts <- confined
                installer.SystemPath <- [ systemProgram fixture "sh" "runner" ]
                let actor = installer.Start fixture.Env
                let failing = serveScript fixture [ "write README read me"; "exit 3" ]

                match failure (ensure fixture installer actor "h" failing) with
                | RunFailed reason -> Expect.stringContains reason "exited with 3" "the exit code"
                | other -> failtest $"expected the script to fail, got {other}"

                let partial = serveScript fixture [ "write README read me" ]

                match failure (ensure fixture installer actor "h2" partial) with
                | BadArchive reason -> Expect.stringContains reason "bin/tool" "what is missing"
                | other -> failtest $"expected a missing file, got {other}"

                Expect.isFalse (exists fixture (Path.Combine(fixture.Root, "tool"))) "nothing installed"
                Expect.equal (leftovers fixture) [] "nothing left behind"

            test "a package is installed by its manager, a dependency installed first"
            <| fun fixture ->
                let manager = serveManager fixture

                let lockfile =
                    match
                        Planner.plan
                            PlanSettings.defaults
                            [ manager; packaged true ]
                            [
                                {
                                    Ref = { Id = "tool"; Version = "1" }
                                    By = "test"
                                }
                            ]
                            [ target ]
                    with
                    | Ok lockfile -> lockfile
                    | Error e -> failtest $"{e}"

                let installer = Installer(fixture, "a")
                let requests, confined = recordingConfinement ()
                installer.Scripts <- confined
                let actor = installer.Start fixture.Env
                let components = ComponentInstaller.components actor lockfile target installer.Key

                let request =
                    {
                        Holder = "h"
                        Requires = [ { Id = "tool"; Version = "1" } ]
                    }

                match await fixture (components.Ensure request CancellationToken.None) with
                | Ok [ pm; tool ] ->
                    Expect.equal (pm.Id, tool.Id) ("pm", "tool") "the manager first"
                    Expect.isTrue (exists fixture (Path.Combine(tool.Dir, "bin", "tool"))) "what the manager wrote"
                | other -> failtest $"expected both installed, got {other}"

                match List.ofSeq requests with
                | [ request ] -> Expect.isTrue request.Network "a manager downloads what it installs"
                | other -> failtest $"expected one confined command, got {other.Length}"

                match
                    Planner.plan
                        PlanSettings.defaults
                        [ manager; packaged false ]
                        [
                            {
                                Ref = { Id = "tool"; Version = "1" }
                                By = "test"
                            }
                        ]
                        [ target ]
                with
                | Error [ NoMethod(_, _, _, reason) ] ->
                    Expect.stringContains reason "must be among its dependencies" "the manager is a dependency"
                | other -> failtest $"expected the plan to fail, got {other}"
        ]
