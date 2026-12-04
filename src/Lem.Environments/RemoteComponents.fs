namespace Lem.Environments

open System
open System.Threading
open System.Threading.Tasks
open Lem.Components
open Lem.Contracts
open Lem.Effects
open Lem.Envd
open Lem.Rpc
open Lem.Sdk

/// What a call to envd needs: its cancellation.
type internal CallScope =
    {
        Scope: Scope
    }

    interface IScope with
        member env.Scope = env.Scope

/// Components on a machine that is not the host's (T216d): envd's installer installs them there
/// (`components/ensure`), into the machine's install root, while approvals stay on the host. A first
/// install envd has not been told is approved comes back as `NeedsApproval`; the host asks its
/// approver (the grants log: `Approvals.viaGrants`, as for its own installs) and calls again with the
/// approved installs.
[<RequireQualifiedAccess>]
module RemoteComponents =
    /// The most rounds of asking before giving up (each round approves at least one install).
    [<Literal>]
    let MaxRounds = 32

    /// The install specs of a request, fallbacks included, by key.
    let private specsOf (lockfile: Lockfile) (target: TargetTriple) (requires: ComponentRef list) =
        match
            Lockfile.resolve requires lockfile
            |> Result.bind (fun ids -> Lockfile.installs target ids lockfile)
        with
        | Error reason -> Error reason
        | Ok specs ->
            Ok(
                specs
                |> List.collect (fun s -> s :: Option.toList s.Fallback)
                |> List.map (fun s -> string s.Key, s)
                |> Map.ofList
            )

    let private call (client: EnvClient) (request: RemoteEnsure) (cancellation: CancellationToken) =
        task {
            let effect =
                Rpc.call client.Peer EnvProtocol.componentsEnsure (Codec.encode Remote.ensure request)

            let! result =
                Eff.run
                    ({
                        Scope = Scope.ofCancellation cancellation
                    }
                    : CallScope)
                    effect

            match result with
            | Error e -> return Error(ComponentError.Refused $"envd did not install components: {e}")
            | Ok json ->
                match Codec.decode Remote.outcome json with
                | Ok outcome -> return Ok outcome
                | Error issues ->
                    let reasons = issues |> List.map string |> String.concat "; "
                    return Error(ComponentError.Refused $"envd answered something else: {reasons}")
        }

    /// The name of envd's installer in the machine's install root (its roots file): the holder's,
    /// e.g. `environment-<id>` for `environment:<id>`.
    let installerName (holder: string) : string =
        String(
            holder.ToCharArray()
            |> Array.map (fun c ->
                if Char.IsAsciiLetterOrDigit c || c = '-' || c = '_' || c = '.' then
                    c
                else
                    '-')
        )

    /// The components of `lockfile` (planned for the machine's target) on the machine of `client`,
    /// installed by envd into `root`, its installer named after the holder; first installs are
    /// approved by `approve`.
    let over
        (client: EnvClient)
        (root: string)
        (target: TargetTriple)
        (lockfile: Lockfile)
        (approve: ApprovalRequest -> CancellationToken -> Task<ApprovalAnswer>)
        : Components =
        let ensure (request: EnsureRequest) (cancellation: CancellationToken) =
            task {
                if not (Platform.has Feature.Components client.Platform) then
                    return
                        Error(
                            ComponentError.Refused
                                $"envd on {client.Platform.Os}-{client.Platform.Arch} does not install components (version {client.Platform.Version})"
                        )
                else
                    match specsOf lockfile target request.Requires with
                    | Error reason -> return Error(NotLocked reason)
                    | Ok specs ->
                        let approved = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
                        let mutable outcome = None
                        let mutable rounds = 0

                        while outcome.IsNone do
                            rounds <- rounds + 1

                            let remote: RemoteEnsure =
                                {
                                    Installer = installerName request.Holder
                                    Root = root
                                    Target = target
                                    Lockfile = lockfile
                                    Holder = request.Holder
                                    Requires = request.Requires
                                    Approved = List.ofSeq approved
                                }

                            match! call client remote cancellation with
                            | Error e -> outcome <- Some(Error e)
                            | Ok(RemoteOutcome.Installed installed) -> outcome <- Some(Ok installed)
                            | Ok(RemoteOutcome.Failed reason) -> outcome <- Some(Error(ComponentError.Refused reason))
                            | Ok(RemoteOutcome.NeedsApproval _) when rounds >= MaxRounds ->
                                outcome <- Some(Error(ComponentError.Refused "envd kept asking for approvals"))
                            | Ok(RemoteOutcome.NeedsApproval asks) ->
                                for ask in asks do
                                    if outcome.IsNone then
                                        match specs.TryFind ask.Install with
                                        | None ->
                                            outcome <-
                                                Some(
                                                    Error(
                                                        ComponentError.Refused
                                                            $"envd asked about {ask.Install}, which the lockfile does not have"
                                                    )
                                                )
                                        | Some spec ->
                                            let! answer =
                                                approve
                                                    {
                                                        Spec = spec
                                                        Holder = request.Holder
                                                        Attempt = ask.Attempt
                                                    }
                                                    cancellation

                                            match answer with
                                            | Approved _ -> approved.Add ask.Install |> ignore
                                            | Rejected reason ->
                                                outcome <- Some(Error(InstallFailed(ask.Install, Denied reason)))

                                if outcome.IsNone && asks.IsEmpty then
                                    outcome <-
                                        Some(Error(ComponentError.Refused "envd needs approvals it did not name"))

                        return outcome.Value
            }

        { Ensure = ensure }
