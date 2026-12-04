namespace Lem.Envd.Live

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Lem.Components
open Lem.Components.Live
open Lem.Contracts
open Lem.Effects
open Lem.Effects.Live
open Lem.Envd
open Lem.Machines.Host
open Lem.Rpc
open Lem.Sdk

/// The capabilities of envd's installer.
type internal InstallerEnv =
    {
        Clock: Clock
        Trace: Trace
        FsRead: FsRead
        Fs: Fs
        Shell: Shell
        Fetch: Fetch
        InstallFiles: InstallFiles
        Scope: Scope
    }

    interface IClock with
        member env.Clock = env.Clock

    interface ITrace with
        member env.Trace = env.Trace

    interface IFs with
        member env.FsRead = env.FsRead
        member env.Fs = env.Fs

    interface IShell with
        member env.Shell = env.Shell

    interface IFetch with
        member env.Fetch = env.Fetch

    interface IInstallFiles with
        member env.InstallFiles = env.InstallFiles

    interface IScopeWith<InstallerEnv> with
        member env.Scope = env.Scope
        member env.WithScope scope = { env with Scope = scope }

    override env.ToString() = $"InstallerEnv({env.Scope})"

/// Components on envd's machine for the host (`components/ensure`, T216d): an installer of envd's own
/// over the machine's install root, started at the first request and stopped with envd. It installs
/// only what the host approved (the host's grants log decides, spec §13); a first install the host has
/// not approved fails the request with `NeedsApproval`, and the host calls again once it has asked.
/// Install scripts do not run here (no sandbox driver is wired into envd yet): components installed by
/// script fail with the reason.
type EnvdComponents(shell: Shell, systemPath: string list) =
    let gate = new SemaphoreSlim(1, 1)

    let mutable started: (string * string * ComponentInstaller.Installer * InstallerEnv) option =
        None

    let approved = ConcurrentDictionary<string, bool>(StringComparer.Ordinal)
    let waiting = ConcurrentDictionary<string, RemoteApproval>(StringComparer.Ordinal)

    let approve (request: ApprovalRequest) : Eff<InstallerEnv, ApprovalAnswer> =
        let key = string request.Spec.Key

        if approved.ContainsKey key then
            Eff.ret (Approved "the host")
        else
            waiting[key] <-
                {
                    Install = key
                    Attempt = request.Attempt
                }

            Eff.ret (Rejected Remote.AwaitingHost)

    let installerFor (root: string) (name: string) (cancellation: CancellationToken) =
        task {
            do! gate.WaitAsync cancellation

            try
                match started with
                | Some(r, n, installer, env) when r = root && n = name -> return Ok(installer, env)
                | Some(r, n, _, _) -> return Error $"envd's installer serves {n} in {r}, not {name} in {root}"
                | None ->
                    let env =
                        {
                            Clock = SystemClock.clock
                            Trace = Trace.none
                            FsRead = LocalFs.read
                            Fs = LocalFs.write
                            Shell = shell
                            Fetch = HttpFetch.create (HttpFetch.client ())
                            InstallFiles = LocalInstallFiles.files
                            Scope = Scope.root
                        }

                    let settings =
                        { InstallerSettings.create root name approve with
                            SystemPath = systemPath
                            Scripts =
                                ScriptsOff
                                    "install scripts do not run on a machine that is not the host's yet: no sandbox driver confines them there"
                        }

                    let! installer =
                        Eff.run env (ComponentInstaller.start settings (InMemoryEventLog<InstallerEvent>()).Log)

                    started <- Some(root, name, installer, env)
                    return Ok(installer, env)
            finally
                gate.Release() |> ignore
        }

    let ids = ref 0L

    let newKey () =
        "envd-components-" + string (Interlocked.Increment ids)

    /// Installs what the request asks, as `RemoteOutcome`.
    member _.Ensure (request: RemoteEnsure) (cancellation: CancellationToken) : Task<RemoteOutcome> =
        task {
            for key in request.Approved do
                approved[key] <- true

            match! installerFor request.Root request.Installer cancellation with
            | Error reason -> return RemoteOutcome.Failed reason
            | Ok(installer, _) ->
                let components =
                    ComponentInstaller.components installer request.Lockfile request.Target newKey

                match!
                    components.Ensure
                        {
                            Holder = request.Holder
                            Requires = request.Requires
                        }
                        cancellation
                with
                | Ok installed -> return RemoteOutcome.Installed installed
                | Error(InstallFailed(_, Denied reason)) when reason = Remote.AwaitingHost ->
                    let asks = waiting.Values |> List.ofSeq
                    waiting.Clear()
                    return RemoteOutcome.NeedsApproval asks
                | Error e -> return RemoteOutcome.Failed(string e)
        }

    /// The handler of `components/ensure`.
    member this.Handler<'R when 'R :> IScope>() : Handler<'R> =
        Handler.request EnvProtocol.componentsEnsure (fun _ json ->
            fun (env: 'R) ->
                task {
                    match Codec.decode Remote.ensure json with
                    | Error issues ->
                        let reasons = issues |> List.map string |> String.concat "; "

                        return
                            Ok(
                                Codec.encode
                                    Remote.outcome
                                    (RemoteOutcome.Failed $"not a components request: {reasons}")
                            )
                    | Ok request ->
                        let! outcome = this.Ensure request env.Scope.Cancellation
                        return Ok(Codec.encode Remote.outcome outcome)
                })

    /// Stops the installer, if it started.
    member _.Stop() : Task =
        task {
            match started with
            | Some(_, _, installer, env) -> do! Eff.run env (Actor.stop installer)
            | None -> ()
        }
