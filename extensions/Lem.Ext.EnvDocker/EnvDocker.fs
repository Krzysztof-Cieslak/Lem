/// `lem.env.docker` (spec §9, T216c): environments in Docker containers. A container per environment,
/// from the spec's image, idles (`sleep infinity` by default) while the host uploads envd into it (the
/// static Linux build, T216b) and starts it with `docker exec -i` (the piped transport). The workspace
/// is a directory of the image (`existing`) or a host directory mounted at the same path (`mount`).
/// The container is the environment: destroying it removes it, and everything not mounted with it.
/// See README.md, docs/modules/environments.md and docs/spikes/envd-bootstrap.md.
module Lem.Ext.EnvDocker.EnvDocker

open System
open System.Text.RegularExpressions
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Sdk

/// The extension's id: `lem.env.docker`.
let id = Product.extensionId "env.docker"

/// The provider's kind: what specs name in `provider`.
[<Literal>]
let Kind = "docker"

/// Piped only: envd speaks over `docker exec -i`. The workspace is the image's or a host directory
/// mounted into the container.
let caps: ProviderCaps =
    {
        Transports = [ TransportKind.Piped ]
        Suspend = false
        Fork = false
        Snapshots = []
        Materialize = [ MaterializeKind.Existing; MaterializeKind.Mount ]
        Prebaked = false
        Gpu = false
    }

/// The provider's settings (the spec's `config`).
type DockerConfig =
    {
        /// The image, as `docker run` takes it; pulled when missing.
        Image: string
        /// The user the container runs as (`docker run --user`); `None`: the image's.
        User: string option
        /// What the container runs while the host works in it: a program and its arguments, in place
        /// of the image's entrypoint. The image must have it, and `/bin/sh` (T502: images without).
        Idle: string list
    }

    override this.ToString() = $"docker {this.Image}"

/// `sleep infinity`.
let defaultIdle = [ "sleep"; "infinity" ]

let settings: Codec<DockerConfig> =
    Codec.record {
        let! image =
            Codec.field "image" (fun (c: DockerConfig) -> c.Image) (Codec.string |> Codec.nonEmpty)

        and! user =
            Codec.optionalField "user" (fun c -> c.User) (Codec.string |> Codec.nonEmpty)

        and! idle =
            Codec.defaultField
                "idle"
                (fun c -> c.Idle)
                defaultIdle
                (Codec.list (Codec.string |> Codec.nonEmpty)
                 |> Codec.refine (fun idle ->
                     if List.isEmpty idle then
                         Error "expected a program and its arguments, got an empty list"
                     else
                         Ok()))

        return
            {
                Image = image
                User = user
                Idle = idle
            }
    }
    |> Codec.strict
    |> Codec.describe
        "The Docker provider's settings: the image (required), the user the container runs as, and what it idles with (default sleep infinity)."

/// The spec's `config`, checked as `settings` (unknown members refused).
let config: Codec<Json> =
    settings
    |> Codec.map (Codec.encode settings) (fun json ->
        match Codec.decode settings json with
        | Ok config -> config
        | Error issues -> invalidArg (nameof json) $"not a Docker provider config: {issues}")

/// The product's data directory in a container: envd binaries (`envd/<version>`) and the
/// environments' homes (`environments/<id>`).
let dataDir = $"/opt/{Product.Name}"

/// The component install root in a container (`InstallRoot.DirName` under the data directory), where
/// envd installs the environment's components (T216d).
let runtimes = $"{dataDir}/runtimes"

/// The home of an environment in its container.
let homeOf (id: string) = $"{dataDir}/environments/{id}"

/// The container of an environment: named after its id, so creating is idempotent.
let containerName (id: string) = $"{Product.Name}-env-{id}"

/// The labels the provider puts on its containers: which provider made it, and the lease.
let providerLabel = $"{Product.Name}.provider"

let leaseLabel = $"{Product.Name}.lease"

/// Environment ids name containers: letters, digits, `-` and `_`.
let private validId (id: string) =
    Regex.IsMatch(id, "^[A-Za-z0-9_-]{1,128}$")

let private workspaceIssue (message: string) =
    ProviderError.Invalid [ Issue.at [ PathSegment.Key "workspace"; PathSegment.Key "path" ] message ]

let private host: Eff<IProviderEnv, HostInfo> =
    Eff.asks (fun (env: IProviderEnv) -> env.HostInfo)

/// Runs the `docker` client on the host: its standard output, trimmed, or what it said went wrong.
let docker (args: string list) : Eff<IProviderEnv, Result<string, string>> =
    Shell.exec "docker" args
    |> Eff.map (fun result ->
        match result with
        | Ok output when output.ExitCode = 0 -> Ok((Output.stdoutText output).Trim())
        | Ok output ->
            let said = (Output.stderrText output).Trim()

            Error(
                if said = "" then
                    $"docker {List.head args} exited with {output.ExitCode}"
                else
                    said
            )
        | Error e -> Error $"docker could not run: {e}")

/// Runs a `/bin/sh` script in the container, as `user` (`None`: the container's), with arguments.
let private shellIn
    (container: string)
    (user: string option)
    (script: string)
    (args: string list)
    : Eff<IProviderEnv, Result<string, string>> =
    docker (
        [ "exec" ]
        @ (user |> Option.map (fun u -> [ "--user"; u ]) |> Option.defaultValue [])
        @ [ container; "/bin/sh"; "-c"; script; "sh" ]
        @ args
    )

let private failed (message: string) = ProviderError.Failed message

/// A Unix path: absolute, without `.` or `..` segments.
let private unixPath (path: string) =
    path.StartsWith "/"
    && not (path.Split '/' |> Array.exists (fun s -> s = "." || s = ".."))

let private trimSlash (path: string) =
    if path.Length > 1 then path.TrimEnd '/' else path

/// The workspace in the container, and the mount that makes it (`docker run --volume`), if any.
let workspaceOf (host: HostInfo) (workspace: WorkspaceSpec) : Result<string * string option, ProviderError> =
    match workspace.Source, workspace.Path with
    | _, None -> Error(workspaceIssue "the Docker provider needs the workspace's path")
    | MaterializeKind.Existing, Some path ->
        if unixPath path then
            Ok(trimSlash path, None)
        else
            Error(workspaceIssue $"expected an absolute path in the image, got {Json.quote path}")
    | MaterializeKind.Mount, Some path ->
        if host.Target.Os = Os.Windows then
            Error(
                ProviderError.Unsupported
                    "mounting a directory of a Windows host: its paths are not the container's (T502)"
            )
        elif unixPath path then
            // At the same path: what the agent sees is what the person sees on the host.
            Ok(trimSlash path, Some $"{trimSlash path}:{trimSlash path}")
        else
            Error(workspaceIssue $"expected an absolute path on the host, got {Json.quote path}")
    | other, _ -> Error(ProviderError.Unsupported $"{other} workspaces: the Docker provider has existing and mount")

/// The lease of a container, from its label.
let private leaseOf (labels: string) : Lease option =
    match Codec.decodeText (Codec.stringMap Codec.string) labels with
    | Ok labels ->
        match labels.TryFind providerLabel, labels.TryFind leaseLabel with
        | Some Kind, Some lease ->
            match Codec.decodeText EnvSpec.lease lease with
            | Ok lease when lease.Provider = Kind -> Some lease
            | _ -> None
        | _ -> None
    | Error _ -> None

/// The lease of an environment's container, if it exists.
let private existing (id: string) : Eff<IProviderEnv, Lease option> =
    eff {
        match!
            docker
                [
                    "container"
                    "inspect"
                    "--format"
                    "{{json .Config.Labels}}"
                    containerName id
                ]
        with
        | Ok labels -> return leaseOf labels
        | Error _ -> return None
    }

/// Makes the environment's home, owned by the container's user, and checks the workspace.
let private prepare
    (container: string)
    (lease: Lease)
    (mounted: bool)
    : Eff<IProviderEnv, Result<unit, ProviderError>> =
    eff {
        match! shellIn container None "echo \"$(id -u):$(id -g)\"" [] with
        | Error e -> return Error(failed $"the container cannot run /bin/sh: {e}")
        | Ok owner ->
            // The home, and the machine's install root (`<data dir>/runtimes`, where envd installs
            // components, T216d): the container's user's.
            match!
                shellIn
                    container
                    (Some "0")
                    "mkdir -p \"$1\" \"$3\" && chown \"$2\" \"$1\" \"$3\""
                    [ lease.Home; owner; runtimes ]
            with
            | Error e -> return Error(failed $"could not make the environment's home {lease.Home}: {e}")
            | Ok _ ->
                if mounted then
                    return Ok()
                else
                    match! shellIn container None "test -d \"$1\"" [ lease.Workspace ] with
                    | Ok _ -> return Ok()
                    | Error _ ->
                        return Error(workspaceIssue $"the workspace {lease.Workspace} is not a directory in the image")
    }

let create (request: EnvRequest) : Eff<IProviderEnv, Result<Lease, ProviderError>> =
    eff {
        let! host = host

        if not (validId request.Id) then
            return Error(ProviderError.Invalid [ Issue.create $"{Json.quote request.Id} cannot name a container" ])
        else
            match Codec.decode settings request.Spec.Config with
            | Error issues -> return Error(ProviderError.Invalid issues)
            | Ok config ->
                match workspaceOf host request.Spec.Workspace with
                | Error e -> return Error e
                | Ok(workspace, mount) ->
                    let name = containerName request.Id

                    match! existing request.Id with
                    | Some lease ->
                        // Created before: started again if it stopped.
                        match! docker [ "container"; "start"; name ] with
                        | Ok _ -> return Ok lease
                        | Error e -> return Error(failed $"the container {name} did not start: {e}")
                    | None ->
                        let lease =
                            {
                                Id = request.Id
                                Provider = Kind
                                Workspace = workspace
                                Home = homeOf request.Id
                                Data = Map.ofList [ "container", name; "image", config.Image ]
                            }

                        let mountedDir =
                            match mount with
                            | Some _ -> request.Spec.Workspace.Path
                            | None -> None

                        let! hostDir =
                            match mountedDir with
                            | Some dir -> Fs.stat dir |> Eff.map Some
                            | None -> Eff.ret None

                        match hostDir with
                        | Some(Ok entry) when entry.Kind <> EntryKind.Directory ->
                            return Error(workspaceIssue $"the workspace {entry.Path} is not a directory")
                        | Some(Error _) ->
                            return Error(workspaceIssue $"the workspace {mountedDir.Value} does not exist on the host")
                        | _ ->
                            let args =
                                [
                                    "run"
                                    "--detach"
                                    "--name"
                                    name
                                    "--label"
                                    $"{providerLabel}={Kind}"
                                    "--label"
                                    $"{leaseLabel}={Codec.encodeText EnvSpec.lease lease}"
                                    match config.User with
                                    | Some user ->
                                        "--user"
                                        user
                                    | None -> ()
                                    match mount with
                                    | Some volume ->
                                        "--volume"
                                        volume
                                    | None -> ()
                                    "--entrypoint"
                                    List.head config.Idle
                                    config.Image
                                    yield! List.tail config.Idle
                                ]

                            match! docker args with
                            | Error e -> return Error(failed $"the container did not start from {config.Image}: {e}")
                            | Ok _ ->
                                match! prepare name lease mount.IsSome with
                                | Ok() -> return Ok lease
                                | Error e ->
                                    // Nothing half-made stays behind.
                                    let! _ = docker [ "rm"; "--force"; "--volumes"; name ]
                                    return Error e
    }

let private archOf (text: string) : Arch option =
    match text with
    | "amd64"
    | "x86_64" -> Some Arch.X64
    | "arm64"
    | "aarch64" -> Some Arch.Arm64
    | _ -> None

/// Linux on the image's architecture; the C library is the image's (musl where its loader is).
let platform (lease: Lease) : Eff<IProviderEnv, Result<EnvMachine, ProviderError>> =
    eff {
        let name = containerName lease.Id

        match! docker [ "container"; "inspect"; "--format"; "{{.Image}}"; name ] with
        | Error e -> return Error(failed $"no container {name}: {e}")
        | Ok image ->
            match! docker [ "image"; "inspect"; "--format"; "{{.Os}} {{.Architecture}}"; image ] with
            | Error e -> return Error(failed $"the image of {name}: {e}")
            | Ok described ->
                match described.Split ' ' with
                | [| "linux"; arch |] ->
                    match archOf arch with
                    | None -> return Error(ProviderError.Unsupported $"containers on {arch}: x64 and arm64 only")
                    | Some arch ->
                        let! libc =
                            shellIn
                                name
                                None
                                "if ls /lib/ld-musl-* >/dev/null 2>&1; then echo musl; else echo glibc; fi"
                                []

                        return
                            Ok
                                {
                                    Target =
                                        TargetTriple.create
                                            Os.Linux
                                            arch
                                            (Some(if libc = Ok "musl" then Libc.Musl else Libc.Glibc))
                                    DataDir = dataDir
                                    SameHost = false
                                }
                | _ -> return Error(ProviderError.Unsupported $"{described} containers: Linux only")
    }

/// `docker exec -i` in the container: its pipes are the process's.
let exec (lease: Lease, spec: ProcSpec) : Eff<IProviderEnv, Result<Proc, ProviderError>> =
    let variables =
        match spec.Env with
        | Inherit changes ->
            if changes |> List.exists (fun (_, value) -> value.IsNone) then
                Error(ProviderError.Unsupported "removing a container's variables: docker exec only adds them")
            else
                Ok [ for name, value in changes -> [ "--env"; $"{name}={value.Value}" ] ]
                |> Result.map List.concat
        | Exactly _ ->
            Error(
                ProviderError.Unsupported
                    "exactly these variables: docker exec adds to the container's, it cannot start from none"
            )

    match variables with
    | Error e -> Eff.ret (Error e)
    | Ok variables ->
        let program =
            match spec.Program with
            | Program.Exec(file, args) -> file :: args
            | Program.Script script -> [ "/bin/sh"; "-c"; script ]

        let args =
            [ "exec"; "--interactive" ]
            @ (spec.Cwd
               |> Option.map (fun cwd -> [ "--workdir"; cwd ])
               |> Option.defaultValue [])
            @ variables
            @ [ containerName lease.Id ]
            @ program

        // The docker client runs with the host's variables (DOCKER_HOST, its config); none of them
        // reach the container.
        Shell.spawn
            {
                Program = Program.Exec("docker", args)
                Cwd = None
                Env = Inherit []
            }
        |> Eff.map (Result.mapError (fun e -> failed $"docker exec did not start: {e}"))

let private parentOf (path: string) =
    match path.LastIndexOf '/' with
    | at when at > 0 -> path.Substring(0, at)
    | _ -> "/"

/// `docker cp` into the container: its directories made first (docker cp makes none), then copied
/// beside the destination and renamed over it, so a running binary there is replaced, not rewritten.
let upload (lease: Lease, upload: Upload) : Eff<IProviderEnv, Result<unit, ProviderError>> =
    eff {
        let name = containerName lease.Id
        let staged = upload.Destination + ".uploading"

        if not (unixPath upload.Destination) then
            return Error(ProviderError.Invalid [ Issue.create $"expected an absolute path, got {upload.Destination}" ])
        else
            match! shellIn name (Some "0") "mkdir -p \"$1\"" [ parentOf upload.Destination ] with
            | Error e -> return Error(failed $"could not make {parentOf upload.Destination}: {e}")
            | Ok _ ->
                match! docker [ "cp"; upload.Source; $"{name}:{staged}" ] with
                | Error e -> return Error(failed $"docker cp {upload.Source}: {e}")
                | Ok _ ->
                    let mode = if upload.Executable then "0755" else "0644"

                    match!
                        shellIn
                            name
                            (Some "0")
                            "chown 0:0 \"$1\" && chmod \"$3\" \"$1\" && mv -f \"$1\" \"$2\""
                            [ staged; upload.Destination; mode ]
                    with
                    | Error e -> return Error(failed $"could not put {upload.Destination} in place: {e}")
                    | Ok _ -> return Ok()
    }

/// Removes the container, and its anonymous volumes. Gone already is done; a mounted workspace stays.
let destroy (lease: Lease) : Eff<IProviderEnv, Result<unit, ProviderError>> =
    eff {
        if not (validId lease.Id) then
            return Error(ProviderError.Invalid [ Issue.create $"{Json.quote lease.Id} cannot name a container" ])
        else
            match! existing lease.Id with
            | None -> return Ok()
            | Some _ ->
                match! docker [ "rm"; "--force"; "--volumes"; containerName lease.Id ] with
                | Ok _ -> return Ok()
                | Error e when e.Contains "No such container" -> return Ok()
                | Error e -> return Error(failed e)
    }

/// The leases of the provider's containers, running or not, from their labels.
let list: Eff<IProviderEnv, Result<Lease list, ProviderError>> =
    eff {
        match!
            docker
                [
                    "container"
                    "ls"
                    "--all"
                    "--filter"
                    $"label={providerLabel}={Kind}"
                    "--format"
                    "{{.Names}}"
                ]
        with
        | Error e -> return Error(failed e)
        | Ok "" -> return Ok []
        | Ok names ->
            let names = names.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

            match! docker ([ "container"; "inspect"; "--format"; "{{json .Config.Labels}}" ] @ names) with
            | Error e -> return Error(failed e)
            | Ok labels ->
                return
                    labels.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> List.ofArray
                    |> List.choose leaseOf
                    |> Ok
    }

/// The provider.
let provider: EnvProvider =
    {
        Kind = Kind
        Description = "Environments in Docker containers: an image, its workspace or a mounted one, envd uploaded."
        Caps = caps
        Config = config
        Create = create
        Platform = platform
        Exec = exec
        Upload = upload
        Connect = None
        Suspend = None
        Resume = None
        Snapshot = None
        Fork = None
        Destroy = destroy
        List = list
    }

/// The package's manifest: native (a provider is code), contributing the `docker` provider.
let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description = Some "Environments in Docker containers: envd uploaded into a container from an image."
        Contributions = [ Declare.contribution EnvProviders.contributionType Kind ]
    }

/// The package as a native extension.
let extension: Extension =
    {
        Manifest = manifest
        Activate =
            eff { return Activation.create [ Contribution.create EnvProviders.contributionType Kind provider ] [] }
    }

/// Every issue with the package's data: its manifest and its provider. Empty for what ships.
let check () : Issue list =
    Manifest.check manifest @ EnvProviders.validate provider
