namespace Lem.Agents

open System
open Lem.Contracts
open Lem.Sdk

/// Agents imported from other tools' agent files (spec §7.2): Claude Code's subagents
/// (`.claude/agents/*.md`) and OpenCode's agents (`.opencode/agent/*.md`). Their tools become capabilities;
/// what does not map is said in notes, never dropped silently.
[<RequireQualifiedAccess>]
module Import =
    /// An imported agent and what the import could not carry over.
    type Imported = { Agent: AgentDef; Notes: string list }

    /// Claude Code's tools, as capabilities.
    let claudeTools: (string * string list) list =
        [
            "Read", [ "fs.read" ]
            "NotebookRead", [ "fs.read" ]
            "Grep", [ "repo"; "fs.read" ]
            "Glob", [ "repo"; "fs.read" ]
            "LS", [ "fs.read" ]
            "Write", [ "fs.write" ]
            "Edit", [ "fs.write" ]
            "MultiEdit", [ "fs.write" ]
            "NotebookEdit", [ "fs.write" ]
            "Bash", [ "shell"; "jobs" ]
            "BashOutput", [ "jobs" ]
            "KillShell", [ "jobs" ]
            "WebFetch", [ "net" ]
            "WebSearch", [ "net" ]
            "Task", [ "agents" ]
            "TodoWrite", []
        ]

    let private field (name: string) (json: Json) =
        Json.tryField name json |> Option.defaultValue Json.Null

    let private text (json: Json) =
        match json with
        | Json.String s when s.Trim() <> "" -> Some(s.Trim())
        | _ -> None

    let private claudeModel (json: Json) (notes: ResizeArray<string>) : ModelChoice option =
        match text json with
        | None
        | Some "inherit" -> None
        | Some alias when alias.Contains '/' -> Some(ModelChoice.Ref alias)
        | Some alias ->
            notes.Add
                $"model {alias}: a Claude Code alias, kept as the model anthropic/{alias} (set model to a role or a model)"

            Some(ModelChoice.Ref("anthropic/" + alias))

    /// A Claude Code subagent: `name`, `description`, `tools` (a comma-separated list, or none: every tool),
    /// `model` (`sonnet`, `opus`, `haiku`, `inherit`), and the system prompt in the body.
    let claudeCode (path: string) (content: string) : Result<Imported, string list> =
        match Frontmatter.read content with
        | Error e -> Error [ "frontmatter: " + e ]
        | Ok(json, body) ->
            let notes = ResizeArray<string>()

            let capabilities =
                match field "tools" json with
                | Json.Null -> None
                | value ->
                    let names =
                        match value with
                        | Json.String s ->
                            s.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
                            |> List.ofArray
                        | Json.Array items -> items |> List.choose text
                        | _ -> []

                    names
                    |> List.collect (fun tool ->
                        match claudeTools |> List.tryFind (fun (name, _) -> name = tool) with
                        | Some(_, caps) -> caps
                        | None when tool.StartsWith "mcp__" ->
                            notes.Add $"tool {tool}: MCP tools are not imported"
                            []
                        | None ->
                            notes.Add $"tool {tool}: unknown to the import"
                            [])
                    |> fun caps -> "llm" :: caps |> List.distinct |> List.sort |> Some

            let model = claudeModel (field "model" json) notes

            for name, _ in
                (match json with
                 | Json.Object members -> members
                 | _ -> []) do
                if not (List.contains name [ "name"; "description"; "tools"; "model"; "color" ]) then
                    notes.Add $"{name}: not imported"

            let frontmatter =
                Json.Object(
                    [
                        yield!
                            (match text (field "name" json) with
                             | Some name -> [ "name", Json.String(Definition.nameOfFile name) ]
                             | None -> [])
                        "description", (text (field "description" json) |> Option.defaultValue "" |> Json.String)
                    ]
                )

            Definition.ofJson (AgentSource.Imported("claude-code", path)) (Definition.nameOfFile path) body frontmatter
            |> Result.map (fun agent ->
                {
                    Agent =
                        { agent with
                            Capabilities = capabilities
                            Model = model
                        }
                    Notes = List.ofSeq notes
                })

    /// OpenCode's tool switches, as capabilities.
    let openCodeTools: (string * string list) list =
        [
            "read", [ "fs.read" ]
            "list", [ "fs.read" ]
            "grep", [ "repo" ]
            "glob", [ "repo" ]
            "write", [ "fs.write" ]
            "edit", [ "fs.write" ]
            "patch", [ "fs.write" ]
            "bash", [ "shell"; "jobs" ]
            "webfetch", [ "net" ]
            "task", [ "agents" ]
            "todowrite", []
            "todoread", []
        ]

    /// An OpenCode agent: `description`, `mode` (`primary`, `subagent`, `all`), `model` (`<provider>/<model>`),
    /// `tools` (switches: `write: false`), `permission` (`edit`, `bash`, `webfetch`: `deny` takes the tool away),
    /// `prompt` or the body.
    let openCode (path: string) (content: string) : Result<Imported, string list> =
        match Frontmatter.read content with
        | Error e -> Error [ "frontmatter: " + e ]
        | Ok(json, body) ->
            let notes = ResizeArray<string>()

            let mutable caps =
                Capabilities.all |> List.filter (fun c -> c <> "shell.test") |> Set.ofList

            let remove (tool: string) =
                match openCodeTools |> List.tryFind (fun (name, _) -> name = tool) with
                | Some(_, removed) -> caps <- Set.difference caps (Set.ofList removed)
                | None -> notes.Add $"tool {tool}: unknown to the import"

            match field "tools" json with
            | Json.Object switches ->
                for tool, value in switches do
                    match value with
                    | Json.Bool false -> remove tool
                    | Json.Bool true -> ()
                    | _ -> notes.Add $"tools.{tool}: expected true or false"
            | Json.Null -> ()
            | _ -> notes.Add "tools: expected switches"

            match field "permission" json with
            | Json.Object rules ->
                for tool, value in rules do
                    match tool, value with
                    | "edit", Json.String "deny" ->
                        remove "write"
                        remove "edit"
                        remove "patch"
                    | tool, Json.String "deny" -> remove tool
                    | _, Json.String "ask" -> notes.Add $"permission.{tool}: ask is what lem's grants do already"
                    | _ -> ()
            | _ -> ()

            match text (field "mode" json) with
            | Some "primary" -> notes.Add "mode primary: imported as an agent sessions can invoke"
            | _ -> ()

            for name in [ "temperature"; "top_p"; "disable" ] do
                if (field name json) <> Json.Null then
                    notes.Add $"{name}: not imported"

            let model =
                match text (field "model" json) with
                | Some model when model.Contains '/' -> Some(ModelChoice.Ref model)
                | Some model -> Some(ModelChoice.Role model)
                | None -> None

            let body =
                match text (field "prompt" json) with
                | Some prompt when not (prompt.StartsWith "{file:") -> prompt
                | Some prompt ->
                    notes.Add $"prompt {prompt}: a file reference; the body is used"
                    body
                | None -> body

            let frontmatter =
                Json.Object
                    [
                        "description", Json.String(text (field "description" json) |> Option.defaultValue "")
                    ]

            Definition.ofJson (AgentSource.Imported("opencode", path)) (Definition.nameOfFile path) body frontmatter
            |> Result.map (fun agent ->
                {
                    Agent =
                        { agent with
                            Capabilities = Some(caps |> Set.toList)
                            Model = model
                        }
                    Notes = List.ofSeq notes
                })
