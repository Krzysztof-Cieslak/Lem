namespace Lem.Host

open System
open System.IO
open System.Security.Cryptography
open System.Text
open Lem.Effects
open Lem.Sdk
open Lem.Extensions

/// A built-in whose package is more than its manifest (spec §16.4): files the binary carries, written
/// into its package directory (`Bundled.extract`) before it starts, and the directories it needs there.
type BundledPackage =
    {
        /// The extension's id.
        Id: string
        /// Its package directory: `<data>/extensions/<id>`.
        Root: string
        /// Paths relative to the package directory, with `/`.
        Files: RuntimeFile list
        Directories: string list
    }

    override this.ToString() = $"bundled {this.Id} in {this.Root}"

/// The extensions built into the binary (spec §16.4): a static list, never loaded from assemblies
/// (Native AOT). Each goes through the same bootstrap as any other extension (admission, then
/// activation), and uses only the public SDK.
[<RequireQualifiedAccess>]
module Builtins =
    /// The contribution types the host knows besides the extension system's own (`Catalog.core`):
    /// models (wires, providers, egress hooks), identity providers, grants, the decision ledger's stores,
    /// and service credentials (auth methods, credential stores, secret sources).
    let catalog: Catalog =
        Catalog.create (
            ModelAccess.contributionTypes
            @ IdentityProviders.contributionTypes
            @ GrantPolicy.contributionTypes
            @ LedgerStores.contributionTypes
            @ AuthMethods.contributionTypes
        )

    /// The bundled packages with files, their directories under `extensions` (`HostPaths.Extensions`):
    /// `lem.exthost.bun`, the Bun extension host, its TypeScript and `lem.runtime.bun`'s configuration
    /// files.
    let bundled (extensions: string) : BundledPackage list =
        [
            {
                Id = Lem.Ext.ExthostBun.ExthostBun.id
                Root = Path.Combine(extensions, Lem.Ext.ExthostBun.ExthostBun.id)
                Files = Lem.Ext.ExthostBun.ExthostBun.files Lem.Ext.RuntimeBun.RuntimeBun.runtime
                Directories = Lem.Ext.ExthostBun.ExthostBun.directories
            }
        ]

    let private rootOf (extensions: string) (id: string) : string option =
        bundled extensions |> List.tryFind (fun p -> p.Id = id) |> Option.map _.Root

    /// The built-ins, in bootstrap order, bundled packages' directories under `extensions`:
    /// `lem.egress.exclusions` reads its own slots (the `variants` capability). `lem.exthost.bun` is a
    /// process extension on the pinned Bun, which the bootstrap's components phase installs.
    let candidates (extensions: string) : Candidate list =
        [
            Package.Native Lem.Ext.EnvLocal.EnvLocal.extension
            // Containers (T216c): envd uploaded into each.
            Package.Native Lem.Ext.EnvDocker.EnvDocker.extension
            // Sandbox drivers: `auto` takes the first that confines processes on an environment's OS,
            // so the confining ones come before `none`.
            Package.Native Lem.Ext.SandboxBubblewrap.Bubblewrap.extension
            Package.Native Lem.Ext.SandboxSeatbelt.Seatbelt.extension
            Package.Native Lem.Ext.SandboxNone.SandboxNone.extension
            // Workspace copies for isolated workflow nodes (T304d, T304g).
            Package.Native(
                Lem.Ext.CopyWorktree.CopyWorktree.extensionAt (
                    IO.Path.Combine(IO.Path.GetDirectoryName(extensions.TrimEnd('/', '\\')) |> nonNull, "worktrees")
                )
            )
            Package.Native Lem.Ext.CopyLane.CopyLane.extension
            // The decision ledger's git store (T302d).
            Package.Native Lem.Ext.LedgerGit.LedgerGit.extension
            // Markdown workflows (T305b).
            Package.Native Lem.Ext.WorkflowMarkdown.WorkflowMarkdown.extension
            // F# workflows (T407).
            Package.Native Lem.Ext.WorkflowFSharp.WorkflowFSharp.extension
            // Safe outputs (T405): the kinds, and the GitHub applier.
            Package.Native Lem.Ext.Outputs.Outputs.extension
            // The workflow templates (T406).
            Package.Native Lem.Ext.WorkflowTemplates.Templates.extension
            Package.Native Lem.Ext.OutputsGitHub.OutputsGitHub.extension
            Package.Native Lem.Ext.IdentityLocalOsUser.LocalOsUser.extension
            Package.Native Lem.Ext.StoreKeyring.StoreKeyring.extension
            Package.Native Lem.Ext.StoreFile.StoreFile.extension
            Package.Native Lem.Ext.StoreEphemeral.StoreEphemeral.extension
            Package.Native Lem.Ext.AuthStandard.AuthStandard.extension
            Package.Native Lem.Ext.ModelAnthropic.Anthropic.extension
            Package.Native Lem.Ext.ModelOpenAI.OpenAI.extension
            Package.Native Lem.Ext.EgressExclusions.EgressExclusions.extension
            Package.Native Lem.Ext.InterpreterBunTs.BunTs.extension
            Package.Manifest(Lem.Ext.RuntimeBun.RuntimeBun.manifest, None)
            Package.Manifest(
                Lem.Ext.ExthostBun.ExthostBun.manifestOn Lem.Ext.RuntimeBun.RuntimeBun.runtime,
                rootOf extensions Lem.Ext.ExthostBun.ExthostBun.id
            )
        ]
        |> List.map (Candidate.create Source.Builtin)

    /// The ids of the built-ins.
    let ids: string list =
        candidates "extensions" |> List.map (fun c -> (Package.manifest c.Package).Id)

/// Writes bundled packages' files into their directories (spec §16.4: extracted with hash checks).
[<RequireQualifiedAccess>]
module Bundled =
    let private utf8 = UTF8Encoding(false)

    let private sha256 (bytes: byte array) : string =
        Convert.ToHexStringLower(SHA256.HashData bytes)

    /// Writes a bundled package's files into its directory, with hash checks: a file already there
    /// whose SHA-256 is the content's stays; any other is written and read back, and must then have
    /// it. Its directories are created. An `Error` names the path that failed.
    let extract<'R when 'R :> IFs and 'R :> IScope> (package: BundledPackage) : Eff<'R, Result<unit, string>> =
        eff {
            let mutable failure = None

            let path (relative: string) =
                Path.Combine(package.Root, relative.Replace('/', Path.DirectorySeparatorChar))

            let directories =
                package.Root :: (package.Directories |> List.map path)
                @ (package.Files
                   |> List.map (fun file -> Path.GetDirectoryName(path file.Name) |> nonNull))
                |> List.distinct

            for directory in directories do
                if failure.IsNone then
                    match! Fs.createDirectory directory with
                    | Ok() -> ()
                    | Error e -> failure <- Some $"{directory}: {e}"

            for file in package.Files do
                if failure.IsNone then
                    let target = path file.Name
                    let bytes = utf8.GetBytes file.Content
                    let expected = sha256 bytes
                    let! existing = Fs.readFile target

                    let intact =
                        match existing with
                        | Ok content -> sha256 content = expected
                        | Error _ -> false

                    if not intact then
                        match! Fs.writeFile target bytes with
                        | Error e -> failure <- Some $"{target}: {e}"
                        | Ok() ->
                            match! Fs.readFile target with
                            | Ok written when sha256 written = expected -> ()
                            | Ok _ ->
                                failure <- Some $"{target}: written, but its content does not have the expected hash"
                            | Error e -> failure <- Some $"{target}: {e}"

            return
                match failure with
                | Some failure -> Error failure
                | None -> Ok()
        }
