namespace Lem.Workflows

open System
open Lem.Contracts

/// Where a workflow of the catalog comes from.
[<RequireQualifiedAccess>]
type WorkflowOrigin =
    /// The host's `workflows` directory.
    | Host
    /// A trusted project's `.lem/workflows`.
    | Project
    /// An extension's `workflow` contribution (T406: the bundled templates); the host's and a project's of
    /// the same name replace it.
    | Extension of id: string

    override this.ToString() =
        match this with
        | Host -> "host"
        | Project -> "project"
        | Extension id -> "extension " + id

/// A workflow file the catalog read: where it is, and its text.
type WorkflowFile =
    {
        Origin: WorkflowOrigin
        Path: string
        Text: string
    }

    override this.ToString() = this.Path

/// A format of workflow files: the file extension it reads (`.json`), and how it turns a file's text into
/// the IR (T304c makes formats extensions' contributions; T305b adds Markdown).
type WorkflowFormat =
    {
        Extension: string
        Read: string -> Result<Json, string list>
    }

    override this.ToString() = "workflow format " + this.Extension

/// A workflow of the catalog.
type CatalogEntry =
    {
        Name: string
        Description: string option
        Inputs: InputSpec list
        /// Offered as a command of its own.
        Command: bool
        Origin: WorkflowOrigin
        Path: string
        /// Its IR.
        Workflow: Json
    }

    override this.ToString() = $"workflow {this.Name} ({this.Path})"

/// The workflows a host offers by name (T305a): its own and, in a trusted project, the project's; a
/// project's replaces the host's of the same name.
type WorkflowCatalog =
    {
        Entries: CatalogEntry list
        /// Files that did not read, and names given twice: the file and what is wrong.
        Issues: (string * string) list
    }

    override this.ToString() =
        $"workflow catalog ({this.Entries.Length})"

[<RequireQualifiedAccess>]
module WorkflowCatalog =
    let empty: WorkflowCatalog = { Entries = []; Issues = [] }

    /// The JSON format: a file holding the IR.
    let json: WorkflowFormat =
        {
            Extension = ".json"
            Read =
                fun text ->
                    match Json.parse text with
                    | Ok json -> Ok json
                    | Error e -> Error [ string e ]
        }

    /// The TypeScript format (T403): a plain-code workflow, its metadata from `export const workflow`.
    let typescript: WorkflowFormat =
        {
            Extension = ".ts"
            Read = TypeScriptFile.read
        }

    /// The format that reads a file, by its extension.
    let formatOf (formats: WorkflowFormat list) (path: string) : WorkflowFormat option =
        formats
        |> List.tryFind (fun f -> path.EndsWith(f.Extension, StringComparison.OrdinalIgnoreCase))

    /// The catalog of files already read into their IR (host files first, then the project's): a
    /// format may be an extension's, whose reading is an effect.
    let ofRead (read: (WorkflowFile * Result<Json, string list>) list) : WorkflowCatalog =
        let issues = ResizeArray<string * string>()

        // A file may hold several workflows (an F# script defines as many as it likes): a JSON array.
        let read =
            read
            |> List.collect (fun (file, ir) ->
                match ir with
                | Ok(Json.Array items) -> items |> List.map (fun item -> file, Ok item)
                | other -> [ file, other ])

        let entries =
            read
            |> List.choose (fun (file, ir) ->
                match ir |> Result.bind (fun ir -> Ir.parse ir |> Result.map (fun w -> w, ir)) with
                | Error problems ->
                    for p in problems do
                        issues.Add((file.Path, p))

                    None
                | Ok(workflow, ir) ->
                    Some
                        {
                            Name = workflow.Name
                            Description = workflow.Description
                            Inputs = workflow.Inputs
                            Command = workflow.Command
                            Origin = file.Origin
                            Path = file.Path
                            Workflow = ir
                        })

        // The last of a name wins (the project's over the host's); two in one place is an issue.
        let named =
            entries
            |> List.fold
                (fun (acc: CatalogEntry list) entry ->
                    match acc |> List.tryFind (fun e -> e.Name = entry.Name) with
                    | Some earlier when earlier.Origin = entry.Origin ->
                        issues.Add((entry.Path, $"another workflow is named {entry.Name} ({earlier.Path})"))
                        acc
                    | Some _ -> (acc |> List.filter (fun e -> e.Name <> entry.Name)) @ [ entry ]
                    | None -> acc @ [ entry ])
                []

        {
            Entries = named |> List.sortBy _.Name
            Issues = List.ofSeq issues
        }

    /// The catalog of files (host files first, then the project's), each read by its format.
    let build (formats: WorkflowFormat list) (files: WorkflowFile list) : WorkflowCatalog =
        files
        |> List.choose (fun file ->
            formatOf formats file.Path
            |> Option.map (fun format -> file, format.Read file.Text))
        |> ofRead

    let tryFind (name: string) (catalog: WorkflowCatalog) : CatalogEntry option =
        catalog.Entries |> List.tryFind (fun e -> e.Name = name)

    /// A workflow with every `sub` that names a workflow of the catalog replaced by its IR, recursively,
    /// so a run's input holds all it runs; unknown names and cycles are problems.
    let inlineSubs (catalog: WorkflowCatalog) (workflow: Json) : Result<Json, string list> =
        let problems = ResizeArray<string>()

        let rec walk (seen: string list) (json: Json) : Json =
            match json with
            | Json.Object fields ->
                Json.Object(
                    fields
                    |> List.map (fun (k, v) ->
                        match k, v with
                        | "sub", Json.Object sub ->
                            let replaced =
                                sub
                                |> List.map (fun (sk, sv) ->
                                    match sk, sv with
                                    | "workflow", Json.String name ->
                                        if List.contains name seen then
                                            problems.Add
                                                $"""workflows run each other in a cycle: {String.concat " → " (List.rev (name :: seen))}"""

                                            sk, sv
                                        else
                                            match tryFind name catalog with
                                            | Some entry -> sk, walk (name :: seen) entry.Workflow
                                            | None ->
                                                problems.Add $"no workflow {name} in the catalog"
                                                sk, sv
                                    | _ -> sk, walk seen sv)

                            k, Json.Object replaced
                        | _ -> k, walk seen v)
                )
            | Json.Array items -> Json.Array(items |> List.map (walk seen))
            | other -> other

        let self =
            match Json.tryField "name" workflow with
            | Some(Json.String name) -> [ name ]
            | _ -> []

        let result = walk self workflow

        if problems.Count > 0 then
            Error(List.ofSeq problems |> List.distinct)
        else
            Ok result
