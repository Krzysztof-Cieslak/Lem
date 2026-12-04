namespace Lem.Components

open Lem.Contracts
open Lem.Sdk

/// What the host asks the installer of another machine (T216d): envd installs the lockfile's
/// components there, into the machine's install root, with an installer of its own. Approvals stay
/// on the host (its grants log): envd installs only what the host approved, and otherwise says which
/// installs need approval, so the host asks and calls again.
type RemoteEnsure =
    {
        /// The installer's name in the machine's install root (its roots file): the environment's.
        Installer: string
        /// The machine's install root (`<data dir>/runtimes`), in its syntax.
        Root: string
        /// The machine's target: what the lockfile's installs are for.
        Target: TargetTriple
        /// The lockfile, planned for that target.
        Lockfile: Lockfile
        /// Who uses them, e.g. `environment:<id>`.
        Holder: string
        Requires: ComponentRef list
        /// The installs (`InstallKey` text) whose first install the host approved.
        Approved: string list
    }

    override this.ToString() =
        $"{this.Holder} on {this.Target}: {this.Requires.Length} requirements"

/// An install that waits for the host's approval: its key and the installer's attempt.
type RemoteApproval =
    {
        Install: string
        Attempt: int
    }

    override this.ToString() =
        $"{this.Install} (attempt {this.Attempt})"

/// What the other machine's installer did.
[<RequireQualifiedAccess>]
type RemoteOutcome =
    /// Installed (or found), dependencies first, with paths on that machine.
    | Installed of InstalledComponent list
    /// Nothing failed, but these first installs need the host's approval: ask, then call again.
    | NeedsApproval of RemoteApproval list
    | Failed of reason: string

    override this.ToString() =
        match this with
        | Installed components -> $"installed {components.Length}"
        | NeedsApproval installs -> $"needs approval for {installs.Length}"
        | Failed reason -> $"failed: {reason}"

[<RequireQualifiedAccess>]
module Remote =
    /// The reason a remote installer gives an install the host has not approved yet.
    [<Literal>]
    let AwaitingHost = "awaiting the host's approval"

    let private pairs: Codec<(string * string) list> =
        Codec.list (Codec.tuple2 Codec.string Codec.string)

    let installed: Codec<InstalledComponent> =
        Codec.record {
            let! id = Codec.field "id" (fun (c: InstalledComponent) -> c.Id) Codec.string
            and! version = Codec.field "version" (fun c -> c.Version) SemVer.codec
            and! dir = Codec.field "dir" (fun c -> c.Dir) Codec.string
            and! bin = Codec.field "bin" (fun c -> c.Bin) pairs
            and! env = Codec.field "env" (fun c -> c.Env) pairs

            return
                {
                    Id = id
                    Version = version
                    Dir = dir
                    Bin = bin
                    Env = env
                }
        }

    let ensure: Codec<RemoteEnsure> =
        Codec.record {
            let! installer =
                Codec.field "installer" (fun (r: RemoteEnsure) -> r.Installer) (Codec.string |> Codec.nonEmpty)

            and! root = Codec.field "root" (fun r -> r.Root) (Codec.string |> Codec.nonEmpty)
            and! target = Codec.field "target" (fun r -> r.Target) TargetTriple.codec
            and! lockfile = Codec.field "lockfile" (fun r -> r.Lockfile) Lockfile.codec

            and! holder =
                Codec.field "holder" (fun r -> r.Holder) (Codec.string |> Codec.nonEmpty)

            and! requires =
                Codec.field "requires" (fun r -> r.Requires) (Codec.list Manifest.componentRef)

            and! approved =
                Codec.defaultField "approved" (fun r -> r.Approved) [] (Codec.list Codec.string)

            return
                {
                    Installer = installer
                    Root = root
                    Target = target
                    Lockfile = lockfile
                    Holder = holder
                    Requires = requires
                    Approved = approved
                }
        }

    let private approval: Codec<RemoteApproval> =
        Codec.record {
            let! install =
                Codec.field "install" (fun (a: RemoteApproval) -> a.Install) Codec.string

            and! attempt = Codec.field "attempt" (fun a -> a.Attempt) Codec.int
            return { Install = install; Attempt = attempt }
        }

    /// `{"installed": [...]}`, `{"needsApproval": [...]}` or `{"failed": "..."}`.
    let outcome: Codec<RemoteOutcome> =
        Codec.record {
            let! installed =
                Codec.optionalField
                    "installed"
                    (fun (o: RemoteOutcome) ->
                        match o with
                        | RemoteOutcome.Installed c -> Some c
                        | _ -> None)
                    (Codec.list installed)

            and! needs =
                Codec.optionalField
                    "needsApproval"
                    (fun o ->
                        match o with
                        | RemoteOutcome.NeedsApproval a -> Some a
                        | _ -> None)
                    (Codec.list approval)

            and! failed =
                Codec.optionalField
                    "failed"
                    (fun o ->
                        match o with
                        | RemoteOutcome.Failed reason -> Some reason
                        | _ -> None)
                    Codec.string

            return
                match installed, needs, failed with
                | Some c, _, _ -> RemoteOutcome.Installed c
                | None, Some a, _ -> RemoteOutcome.NeedsApproval a
                | None, None, Some reason -> RemoteOutcome.Failed reason
                | None, None, None -> RemoteOutcome.Failed "the installer said nothing"
        }
