/// `lem.workflow.markdown` (spec §8.4, T305b): Markdown workflows. A `.md` file in a workflow folder is a
/// workflow: its frontmatter holds the IR's top-level members (`name`, `description`, `command`,
/// `inputs`, `budget`, `result`, …), the text before the first `##` heading is its instructions, and each
/// `## <id>` section is a node: a YAML block (a ```yaml fence, or `key: value` lines at its start) with the
/// node's members, a ```sh fence for a `run` node's command, and its text: an agent node's input or a goal
/// node's objective. `###` sections inside a `fanOut` or `loop` section are its body's nodes. A native
/// extension built only on the public SDK; it contributes a `workflow-format` for `.md`. See README.md
/// and docs/modules/workflows.md (Markdown workflows).
module Lem.Ext.WorkflowMarkdown.WorkflowMarkdown

open System
open System.Text.RegularExpressions
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Sdk

/// The extension's id: `lem.workflow.markdown`.
let id = Product.extensionId "workflow.markdown"

/// The contribution's id.
[<Literal>]
let Name = "markdown"

/// A line of the body, with its number in the file.
type private Line = { Number: int; Text: string }

/// A `##` (or deeper) section: its heading's level, id, title and line, and its lines.
type private Section =
    {
        Level: int
        Id: string
        Title: string option
        Number: int
        Lines: Line list
    }

let private heading =
    Regex(@"^(#{2,6})\s+(.+?)\s*#*\s*$", RegexOptions.CultureInvariant)

/// `id — title`, `id - title`, `id: title` or `id`.
let private idAndTitle =
    Regex(@"^`?([A-Za-z_][A-Za-z0-9_-]*)`?\s*(?:(?:—|–|-|:)\s*(.+))?$", RegexOptions.CultureInvariant)

let private yamlKey =
    Regex(@"^[A-Za-z_][A-Za-z0-9_-]*:(\s|$)", RegexOptions.CultureInvariant)

let private isFence (text: string) =
    let t = text.TrimStart()

    t.StartsWith("```", StringComparison.Ordinal)
    || t.StartsWith("~~~", StringComparison.Ordinal)

/// Splits lines into the text before the first heading of `level` and the sections at that level
/// (headings inside fences are text).
let private sections (level: int) (lines: Line list) : Line list * Section list * string list =
    let problems = ResizeArray<string>()
    let preamble = ResizeArray<Line>()
    let found = ResizeArray<Section>()

    let mutable current: (int * string * string option * ResizeArray<Line>) option =
        None

    let mutable fenced = false

    let close () =
        match current with
        | Some(number, sid, title, body) ->
            found.Add
                {
                    Level = level
                    Id = sid
                    Title = title
                    Number = number
                    Lines = List.ofSeq body
                }
        | None -> ()

    for line in lines do
        if isFence line.Text then
            fenced <- not fenced

        let m = heading.Match line.Text

        if
            not fenced
            && not (isFence line.Text)
            && m.Success
            && m.Groups[1].Value.Length = level
        then
            close ()
            let text = m.Groups[2].Value
            let parts = idAndTitle.Match text

            if parts.Success then
                let title =
                    if parts.Groups[2].Success then
                        Some(parts.Groups[2].Value.Trim())
                    else
                        None

                current <- Some(line.Number, parts.Groups[1].Value, title, ResizeArray())
            else
                problems.Add
                    $"line {line.Number}: a node's heading is its id (letters, digits, _ and -), then optionally — and a title: {text}"

                current <- Some(line.Number, "", None, ResizeArray())
        else
            match current with
            | Some(_, _, _, body) -> body.Add line
            | None -> preamble.Add line

    close ()
    List.ofSeq preamble, List.ofSeq found, List.ofSeq problems

let private textOf (lines: Line list) : string =
    (lines |> List.map _.Text |> String.concat "\n").Trim()

/// A section's parts: its YAML (members), its first shell fence, the rest of its text, and its
/// subsections' lines.
let private parts (section: Section) : Result<Json * string option * string * Line list, string list> =
    let lines = Array.ofList section.Lines
    let problems = ResizeArray<string>()
    let mutable i = 0

    // Blank lines before the members.
    while i < lines.Length && lines[i].Text.Trim() = "" do
        i <- i + 1

    let mutable yaml: (int * string) option = None

    // Members as a ```yaml fence, or as `key: value` lines (with their indented lines) at the start.
    if i < lines.Length then
        let first = lines[i].Text.Trim()

        if first = "```yaml" || first = "```yml" then
            let start = i
            i <- i + 1
            let body = ResizeArray<string>()

            while i < lines.Length && not (isFence lines[i].Text) do
                body.Add lines[i].Text
                i <- i + 1

            i <- i + 1
            yaml <- Some(lines[start].Number, String.concat "\n" body)
        elif yamlKey.IsMatch lines[i].Text then
            let start = i
            let body = ResizeArray<string>()

            while i < lines.Length
                  && lines[i].Text.Trim() <> ""
                  && (yamlKey.IsMatch lines[i].Text || Char.IsWhiteSpace lines[i].Text[0]) do
                body.Add lines[i].Text
                i <- i + 1

            yaml <- Some(lines[start].Number, String.concat "\n" body)

    let members =
        match yaml with
        | None -> Json.Object []
        | Some(number, text) ->
            match Frontmatter.parse text with
            | Ok(Json.Object _ as json) -> json
            | Ok _ ->
                problems.Add $"line {number}: a node's members are a map (key: value)"
                Json.Object []
            | Error e ->
                // The parser counts from the block's first line.
                let m = Regex.Match(e, @"^line (\d+): (.*)$")

                if m.Success then
                    problems.Add $"line {number + int m.Groups[1].Value - 1}: {m.Groups[2].Value}"
                else
                    problems.Add $"line {number}: {e}"

                Json.Object []

    // The rest: the first shell fence is a command; deeper headings start the subsections.
    let prose = ResizeArray<Line>()
    let sub = ResizeArray<Line>()
    let mutable command: string option = None
    let mutable inSub = false
    let mutable fenced = false

    while i < lines.Length do
        let line = lines[i]
        let m = heading.Match line.Text

        if not fenced && m.Success && m.Groups[1].Value.Length > section.Level then
            inSub <- true

        if inSub then
            sub.Add line
            i <- i + 1
        else
            let t = line.Text.Trim()

            if
                not fenced
                && command.IsNone
                && (t = "```sh" || t = "```bash" || t = "```shell" || t = "```console")
            then
                i <- i + 1
                let body = ResizeArray<string>()

                while i < lines.Length && not (isFence lines[i].Text) do
                    body.Add lines[i].Text
                    i <- i + 1

                i <- i + 1
                command <- Some((String.concat "\n" body).Trim())
            else
                if isFence line.Text then
                    fenced <- not fenced

                prose.Add line
                i <- i + 1

    if problems.Count > 0 then
        Error(List.ofSeq problems)
    else
        Ok(members, command, textOf (List.ofSeq prose), List.ofSeq sub)

let private has (name: string) (json: Json) = (Json.tryField name json).IsSome

let private withMember (name: string) (value: Json) (json: Json) : Json =
    match json with
    | Json.Object fields -> Json.Object((fields |> List.filter (fun (k, _) -> k <> name)) @ [ name, value ])
    | other -> other

/// The nodes of sections at a level, by id, in order.
let rec private nodes (level: int) (lines: Line list) : Result<(string * Json) list, string list> =
    let preamble, found, problems = sections level lines
    ignore preamble
    let all = ResizeArray<string>(problems)

    let built =
        found
        |> List.choose (fun section ->
            match parts section with
            | Error es ->
                all.AddRange es
                None
            | Ok(members, command, prose, sub) ->
                let at = $"line {section.Number} (## {section.Id})"
                let mutable node = members

                match section.Title with
                | Some title when not (has "title" node) -> node <- withMember "title" (Json.String title) node
                | _ -> ()

                match command with
                | Some _ when has "run" node -> all.Add $"{at}: a command both in run and in a sh fence"
                | Some c -> node <- withMember "run" (Json.String c) node
                | None -> ()

                // The text: an agent's input (a task), a goal's objective; otherwise notes for people.
                if prose <> "" then
                    if has "agent" node && not (has "input" node) then
                        node <- withMember "input" (Json.String prose) node
                    else
                        match Json.tryField "goal" node with
                        | Some(Json.Object _ as goal) when not (has "objective" goal) ->
                            node <- withMember "goal" (withMember "objective" (Json.String prose) goal) node
                        | Some(Json.Bool true)
                        | Some Json.Null ->
                            node <- withMember "goal" (Json.Object [ "objective", Json.String prose ]) node
                        | _ -> ()

                // Subsections are the body of a fanOut or a loop.
                let bodyOf (kind: string) =
                    match Json.tryField kind node with
                    | Some(Json.Object _ as body) when not (has "node" body || has "nodes" body) && not sub.IsEmpty ->
                        match nodes (section.Level + 1) sub with
                        | Ok inner -> node <- withMember kind (withMember "nodes" (Json.Object inner) body) node
                        | Error es -> all.AddRange es
                    | _ -> ()

                bodyOf "fanOut"
                bodyOf "loop"

                if section.Id = "" then None else Some(section.Id, node))

    if all.Count > 0 then Error(List.ofSeq all) else Ok built

/// The line the body starts on (after the frontmatter).
let private bodyStart (text: string) : int =
    let lines = text.Replace("\r\n", "\n").Split('\n')

    if lines.Length > 0 && lines[0].Trim() = "---" then
        match lines |> Array.skip 1 |> Array.tryFindIndex (fun l -> l.Trim() = "---") with
        | Some i -> i + 3
        | None -> 1
    else
        1

/// A Markdown workflow's IR, or its problems (each with its line).
let compile (path: string) (text: string) : Result<Json, string list> =
    match Frontmatter.read text with
    | Error e -> Error [ "frontmatter: " + e ]
    | Ok(front, body) ->
        let first = bodyStart text

        ignore body

        // The body's lines as they are in the file, so problems name the file's lines.
        let lines =
            text.Replace("\r\n", "\n").Split('\n')
            |> Array.skip (first - 1)
            |> Array.mapi (fun i t -> { Number = first + i; Text = t })
            |> List.ofArray

        let preamble, _, _ = sections 2 lines

        // A `# Title` line opening the preamble is the document's title, not instructions.
        let preamble =
            match preamble |> List.skipWhile (fun l -> l.Text.Trim() = "") with
            | h :: rest when h.Text.StartsWith("# ", StringComparison.Ordinal) -> rest
            | other -> other

        match nodes 2 lines with
        | Error problems -> Error problems
        | Ok found ->
            let mutable workflow = front

            if not (has "name" workflow) then
                workflow <- withMember "name" (Json.String(IO.Path.GetFileNameWithoutExtension path)) workflow

            let instructions = textOf preamble

            if instructions <> "" && not (has "instructions" workflow) then
                workflow <- withMember "instructions" (Json.String instructions) workflow

            let fromFront =
                match Json.tryField "nodes" workflow with
                | Some(Json.Object fields) -> fields
                | _ -> []

            match fromFront @ found with
            // Neither frontmatter nor sections: not a workflow (a README beside them), and no problem.
            | [] when front = Json.Object [] -> Error []
            | [] -> Error [ "no nodes: write each as a ## <id> section (or nodes in the frontmatter)" ]
            | all -> Ok(withMember "nodes" (Json.Object all) workflow)

/// The format: `.md` files.
let format: WorkflowFormatter =
    {
        Description = "Markdown workflows: a frontmatter, instructions, and a ## section per node."
        Extensions = [ ".md" ]
        Compile = fun source -> Eff.ret (compile source.Path source.Text)
        Runtime = None
    }

let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description = Some "Markdown workflows (.md files in the workflow folders)."
        Contributions = [ Declare.contribution WorkflowFormats.contributionType Name ]
    }

let extension: Extension =
    {
        Manifest = manifest
        Activate = Eff.ret (Activation.create [ Contribution.create WorkflowFormats.contributionType Name format ] [])
    }
