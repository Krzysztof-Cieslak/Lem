/// `lem.workflow.fsharp` (spec §8.4, T407): F# workflows. A `.fsx` file in a workflow folder is a script
/// that `#load "lem.fsx"`s the F# workflows library (`Lem.Workflows.FSharp`, which this extension writes
/// beside it) and defines workflows with its `workflow "name" { }` computation expression. The extension
/// compiles it with `dotnet fsi` (lem is Native AOT and carries no F# compiler: the .NET SDK must be
/// installed) with `LEM_WORKFLOWS_EXPORT=1`, so the library prints each workflow's IR as it is defined, and
/// caches the IR by the script's text. A native extension built only on the public SDK; it contributes a
/// `workflow-format` for `.fsx`. See README.md and docs/modules/workflows.md (F# workflows).
module Lem.Ext.WorkflowFSharp.WorkflowFSharp

open System
open System.Collections.Concurrent
open System.Text
open System.Text.RegularExpressions
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Sdk

/// The extension's id: `lem.workflow.fsharp`.
let id = Product.extensionId "workflow.fsharp"

/// The contribution's id.
[<Literal>]
let Name = "fsharp"

/// The library's file beside the scripts.
[<Literal>]
let LibraryFile = "lem.fsx"

/// The library as lem writes it beside scripts.
let library: string =
    "// Written by lem (lem.workflow.fsharp): the F# workflows library. Do not edit: lem writes it again\n"
    + "// when it differs. Scripts #load it: #load \"lem.fsx\".\n"
    + Library.Source

/// The line the library prints per workflow (`Registry.Marker`).
[<Literal>]
let Marker = "LEM-WORKFLOW "

let private utf8 = UTF8Encoding(false)

/// IRs by the script's text (and the library's): a script compiles once per text in a host.
let private cache = ConcurrentDictionary<string, Result<Json, string list>>()

let private keyOf (text: string) =
    Security.Cryptography.SHA256.HashData(utf8.GetBytes(text + "\n" + library))
    |> Convert.ToHexString

let private compileError =
    Regex(
        @"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\): error (?<code>FS\d+): (?<message>.*)$",
        RegexOptions.CultureInvariant
    )

/// What `dotnet fsi` said, as problems: compile errors with their lines (the script's own as `line N`).
let problemsOf (path: string) (output: string) : string list =
    let lines = output.Replace("\r\n", "\n").Split('\n')

    let errors =
        lines
        |> Array.choose (fun line ->
            let m = compileError.Match(line.Trim())

            if m.Success then
                let file = m.Groups["file"].Value
                let number = m.Groups["line"].Value
                let code = m.Groups["code"].Value
                let message = m.Groups["message"].Value.Trim()

                let where =
                    if IO.Path.GetFileName file = IO.Path.GetFileName path then
                        $"line {number}"
                    else
                        $"{IO.Path.GetFileName file} line {number}"

                Some $"{where}: {code}: {message}"
            else
                None)
        |> Array.distinct
        |> List.ofArray

    if not errors.IsEmpty then
        errors
    else
        let tail =
            lines
            |> Array.filter (fun l -> l.Trim() <> "")
            |> Array.rev
            |> Array.truncate 12
            |> Array.rev
            |> String.concat "\n"

        [ "the script failed: " + tail ]

/// The workflows a script's output holds (`LEM-WORKFLOW <IR>` lines).
let workflowsOf (output: string) : Result<Json list, string list> =
    output.Replace("\r\n", "\n").Split('\n')
    |> Array.filter (fun l -> l.StartsWith(Marker, StringComparison.Ordinal))
    |> Array.map (fun l -> Json.parse (l.Substring Marker.Length) |> Result.mapError (fun e -> $"{e}"))
    |> List.ofArray
    |> List.fold
        (fun acc r ->
            match acc, r with
            | Ok items, Ok item -> Ok(items @ [ item ])
            | Error es, Error e -> Error(es @ [ e ])
            | Error es, Ok _ -> Error es
            | Ok _, Error e -> Error [ e ])
        (Ok [])

/// Writes the library beside a script when it is missing or differs.
let private ensureLibrary (dir: string) : Eff<IFormatEnv, Result<unit, string>> =
    eff {
        let path = IO.Path.Combine(dir, LibraryFile)

        match! Fs.readText path with
        | Ok text when text = library -> return Ok()
        | _ ->
            match! Fs.writeText path library with
            | Ok() -> return Ok()
            | Error e -> return Error $"cannot write {path}: {e}"
    }

/// Compiles a script: its workflows' IR (an array when it defines several), or its problems; a script
/// that defines none (a helper other scripts load), and the library itself, are not workflows.
let compile (source: WorkflowSource) : Eff<IFormatEnv, Result<Json, string list>> =
    eff {
        if IO.Path.GetFileName source.Path = LibraryFile then
            return Error []
        else
            let key = keyOf source.Text

            match cache.TryGetValue key with
            | true, known -> return known
            | _ ->
                let dir =
                    IO.Path.GetDirectoryName source.Path |> Option.ofObj |> Option.defaultValue "."

                match! ensureLibrary dir with
                | Error e -> return Error [ e ]
                | Ok() ->
                    let command: Command =
                        {
                            Spec =
                                {
                                    Program = Program.Exec("dotnet", [ "fsi"; "--quiet"; source.Path ])
                                    Cwd = Some dir
                                    Env = Inherit [ "LEM_WORKFLOWS_EXPORT", Some "1" ]
                                }
                            Stdin = [||]
                        }

                    match! Shell.run command with
                    | Error e ->
                        return Error [ $"F# workflows need the .NET SDK (dotnet fsi), which could not run: {e}" ]
                    | Ok output ->
                        let stdout = utf8.GetString output.Stdout
                        let stderr = utf8.GetString output.Stderr

                        let result =
                            if output.ExitCode <> 0 then
                                Error(problemsOf source.Path (stderr + "\n" + stdout))
                            else
                                match workflowsOf stdout with
                                | Error es -> Error es
                                | Ok [] -> Error []
                                | Ok [ one ] -> Ok one
                                | Ok many -> Ok(Json.Array many)

                        cache[key] <- result
                        return result
    }

/// The format: `.fsx` files.
let format: WorkflowFormatter =
    {
        Description = "F# workflows: scripts with the workflow { } computation expression, run with dotnet fsi."
        Extensions = [ ".fsx" ]
        Compile = compile
    }

let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description = Some "F# workflows (.fsx scripts in the workflow folders), compiled with dotnet fsi."
        Contributions = [ Declare.contribution WorkflowFormats.contributionType Name ]
    }

let extension: Extension =
    {
        Manifest = manifest
        Activate = Eff.ret (Activation.create [ Contribution.create WorkflowFormats.contributionType Name format ] [])
    }
