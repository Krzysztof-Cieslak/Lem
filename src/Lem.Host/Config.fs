namespace Lem.Host

open Lem.Contracts
open Lem.Effects
open Lem.Variants
open Lem.Sdk
open Lem.Environments

/// A config file the host read: the host's (`<data>/config.json`) or a trusted project's
/// (`.lem/config.json`). JSON, read strictly: unknown members are issues, so a typo never goes unseen.
type ConfigFile =
    {
        /// Where it came from, for every value it selects (`Source.Origin`).
        Origin: string
        /// The `variants` member as a layer.
        Variants: Selections
        /// The `environments` member: specs by name.
        Environments: EnvSpec list
        /// `extensions.disabled`: extensions host config turns off (host config only).
        Disabled: string list
        /// `extensions.packages`: extension packages to load, directories holding `lem.extension.json`
        /// (relative paths from the config file's directory; T115c).
        Packages: string list
    }

    override this.ToString() = $"config {this.Origin}"

[<RequireQualifiedAccess>]
module ConfigFile =
    /// The members a host config file may have.
    let hostMembers = [ "variants"; "environments"; "extensions" ]

    /// The members a project's config file may have (read only once the project is trusted).
    let projectMembers = [ "variants"; "environments"; "extensions" ]

    /// `extensions` in host config: what it turns off, and packages to load.
    let private hostExtensions: Codec<string list * string list> =
        Codec.record {
            let! disabled = Codec.defaultField "disabled" fst [] (Codec.list Codec.string)
            and! packages = Codec.defaultField "packages" snd [] (Codec.list Codec.string)
            return disabled, packages
        }

    /// `extensions` in a project's config: packages only (turning extensions off is the host's).
    let private projectExtensions: Codec<string list * string list> =
        Codec.record {
            let! packages = Codec.defaultField "packages" snd [] (Codec.list Codec.string)
            return [], packages
        }

    /// A package's directory as config gives it: absolute, or from the config file's directory.
    let packagePath (origin: string) (path: string) : string =
        if System.IO.Path.IsPathRooted path then
            path
        else
            System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName origin
                |> Option.ofObj
                |> Option.defaultValue ".",
                path
            )

    /// An empty config of a layer (no file).
    let empty (layer: Layer) (origin: string) : ConfigFile =
        {
            Origin = origin
            Variants = Selections.create (Source.create layer origin) []
            Environments = []
            Disabled = []
            Packages = []
        }

    /// A config file's JSON for a layer (`Host` or `Project`), or its issues with paths into the file.
    let ofJson (layer: Layer) (origin: string) (json: Json) : Validation<ConfigFile, Issue> =
        let allowed =
            if layer = Layer.Project then
                projectMembers
            else
                hostMembers

        match json with
        | Json.Object members ->
            let unknown =
                members
                |> List.filter (fun (name, _) -> not (List.contains name allowed))
                |> List.map (fun (name, _) ->
                    Issue.at [ PathSegment.Key name ] $"unknown member; a config file has {Issue.quoteAll allowed}")

            let variants = Selections.ofConfig (Source.create layer origin) json
            let environments = EnvSpecs.ofConfig json

            let extensions =
                match Json.tryField "extensions" json with
                | None
                | Some Json.Null -> Ok([], [])
                | Some extensions ->
                    let members =
                        if layer = Layer.Project then
                            [ "packages" ]
                        else
                            [ "disabled"; "packages" ]

                    let unknownMembers =
                        match extensions with
                        | Json.Object fields ->
                            fields
                            |> List.filter (fun (name, _) -> not (List.contains name members))
                            |> List.map (fun (name, _) ->
                                Issue.at
                                    [ PathSegment.Key "extensions"; PathSegment.Key name ]
                                    $"unknown member; extensions here has {Issue.quoteAll members}")
                        | _ -> []

                    match
                        Codec.decode
                            (if layer = Layer.Project then
                                 projectExtensions
                             else
                                 hostExtensions)
                            extensions
                        |> Result.mapError (List.map (Issue.under (PathSegment.Key "extensions")))
                    with
                    | Ok decoded when unknownMembers.IsEmpty -> Ok decoded
                    | Ok _ -> Error unknownMembers
                    | Error issues -> Error(unknownMembers @ issues)

            let issues =
                unknown
                @ (match variants with
                   | Error issues -> issues
                   | Ok _ -> [])
                @ (match environments with
                   | Error issues -> issues
                   | Ok _ -> [])
                @ (match extensions with
                   | Error issues -> issues
                   | Ok _ -> [])

            match variants, environments, extensions with
            | Ok variants, Ok environments, Ok(disabled, packages) when issues.IsEmpty ->
                Ok
                    {
                        Origin = origin
                        Variants = variants
                        Environments = environments
                        Disabled = disabled
                        Packages = packages |> List.map (packagePath origin)
                    }
            | _ -> Error issues
        | other -> Error [ Issue.expected "an object" other ]

    /// Reads a config file through the filesystem: an empty config if there is none, its issues
    /// (prefixed with the file) if it does not read.
    let read<'R when 'R :> IFsRead and 'R :> IScope>
        (layer: Layer)
        (path: string)
        : Eff<'R, Result<ConfigFile, string list>> =
        eff {
            match! Fs.readText path with
            | Error(FsError.NotFound _) -> return Ok(empty layer path)
            | Error e -> return Error [ $"{path}: {e}" ]
            | Ok text ->
                match Json.parse text with
                | Error e -> return Error [ $"{path}: {e}" ]
                | Ok json ->
                    match ofJson layer path json with
                    | Ok config -> return Ok config
                    | Error issues -> return Error(issues |> List.map (fun issue -> $"{path}: {issue}"))
        }

/// The host's policy file: pins and forbids that only tighten (`Policy.ofJson`).
[<RequireQualifiedAccess>]
module PolicyFile =
    /// Reads a policy file: no policy if there is none.
    let read<'R when 'R :> IFsRead and 'R :> IScope> (path: string) : Eff<'R, Result<Policy list, string list>> =
        eff {
            match! Fs.readText path with
            | Error(FsError.NotFound _) -> return Ok []
            | Error e -> return Error [ $"{path}: {e}" ]
            | Ok text ->
                match Json.parse text with
                | Error e -> return Error [ $"{path}: {e}" ]
                | Ok json ->
                    match Policy.ofJson path json with
                    | Ok policy -> return Ok [ policy ]
                    | Error issues -> return Error(issues |> List.map (fun issue -> $"{path}: {issue}"))
        }
