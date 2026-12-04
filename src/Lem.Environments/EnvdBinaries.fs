namespace Lem.Environments

open Lem
open Lem.Sdk

/// Where the host looks for an envd to upload to a machine that is not its own (spec §9.2, T216b).
/// On the host's machine envd is the running binary; another machine needs a build for its target,
/// copied there with the provider's `Upload` and started with its `Exec`.
type EnvdSources =
    {
        /// The running binary, when it is the fully static Linux build (`Product.StaticLinux`), with
        /// its target: it serves every Linux machine of its architecture as it is.
        Static: (TargetTriple * string) option
        /// Directories on the host holding `<rid>/<binary>`, searched in order: next to the running
        /// binary (an install that ships them), then the data directory's `envd/<version>`.
        Directories: string list
    }

    override this.ToString() =
        $"envd sources ({this.Directories.Length} directories)"

[<RequireQualifiedAccess>]
module EnvdBinaries =
    /// No envd for other machines: only environments on the host's machine start.
    let none: EnvdSources = { Static = None; Directories = [] }

    /// The build an envd for `target` is: for Linux, the fully static one (`linux-musl-<arch>`, built
    /// with `-p:LemStaticLinux=true`), which runs whatever the machine's C library, glibc version or
    /// OpenSSL (docs/spikes/envd-bootstrap.md); elsewhere the target's own.
    let rid (target: TargetTriple) : string =
        match target.Os with
        | Os.Linux -> $"linux-musl-{target.Arch}"
        | Os.MacOs -> $"osx-{target.Arch}"
        | Os.Windows -> $"win-{target.Arch}"

    /// The file name of envd for `target`.
    let fileName (target: TargetTriple) : string =
        Product.binaryName + TargetTriple.exeSuffix target

    /// The directories the host searches by default: `envd` next to the running binary, then
    /// `<data dir>/envd/<version>` (paths in the host's syntax).
    let directories (host: HostInfo) (binary: string) : string list =
        let os = host.Target.Os
        let separator = if os = Os.Windows then [| '\\'; '/' |] else [| '/' |]

        let binaryDir =
            match binary.LastIndexOfAny separator with
            | -1 -> None
            | at -> Some(binary.Substring(0, at))

        [
            match binaryDir with
            | Some dir -> EnvLayout.join os dir "envd"
            | None -> ()
            EnvLayout.join os (EnvLayout.join os host.DataDir "envd") Product.Version
        ]

    /// The sources of a host: its own binary when it is the static Linux build, and the default
    /// directories.
    let forHost (host: HostInfo) (binary: string) (staticLinux: bool) : EnvdSources =
        {
            Static =
                if staticLinux && host.Target.Os = Os.Linux then
                    Some(host.Target, binary)
                else
                    None
            Directories = directories host binary
        }

    /// The host files that would be envd for `target`, in the order they are tried.
    let candidates (hostOs: Os) (sources: EnvdSources) (target: TargetTriple) : string list =
        [
            match sources.Static with
            | Some(own, binary) when target.Os = Os.Linux && own.Os = Os.Linux && own.Arch = target.Arch -> binary
            | _ -> ()
            for dir in sources.Directories do
                EnvLayout.join hostOs (EnvLayout.join hostOs dir (rid target)) (fileName target)
        ]

    /// Where envd goes on the machine: `<data dir>/envd/<version>/<binary>`, so the machine keeps one
    /// per version and hosts of different versions do not replace each other's.
    let destination (machine: EnvMachine) : string =
        let os = machine.Target.Os

        EnvLayout.join
            os
            (EnvLayout.join os (EnvLayout.join os machine.DataDir "envd") Product.Version)
            (fileName machine.Target)

    /// Why no envd was found for `target`, and how to make one.
    let missing (sources: EnvdSources) (hostOs: Os) (target: TargetTriple) : string =
        let looked = candidates hostOs sources target |> String.concat ", "

        let build =
            match target.Os with
            | Os.Linux -> $"dotnet publish src/Lem.Cli -c Release -r {rid target} -p:LemStaticLinux=true"
            | _ -> $"dotnet publish src/Lem.Cli -c Release -r {rid target}"

        $"no envd for {target} on this host (looked for {looked}); build one with `{build}` and put it at the first of those paths"
