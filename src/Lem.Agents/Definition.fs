namespace Lem.Agents

open System
open Lem.Contracts
open Lem.Sdk

/// Agent definitions as JSON (frontmatter, extensions' `agent` contributions, `@lem/sdk`'s `agent()`) and as
/// Markdown files (spec §7.2): the frontmatter's members, and the instructions in the body.
[<RequireQualifiedAccess>]
module Definition =
    /// Whether a name is an agent's: lowercase letters, digits and `-`, starting with a letter.
    let isName (name: string) =
        name.Length > 0
        && name.Length <= 64
        && Char.IsAsciiLetterLower name[0]
        && name
           |> Seq.forall (fun c -> Char.IsAsciiLetterLower c || Char.IsAsciiDigit c || c = '-')

    /// An agent's name as a binding (`lem.agents.<binding>`): camelCase.
    let bindingName (name: string) =
        let parts = name.Split('-', StringSplitOptions.RemoveEmptyEntries)

        parts
        |> Array.mapi (fun i part ->
            if i = 0 then
                part
            else
                string (Char.ToUpperInvariant part[0]) + part.Substring 1)
        |> String.concat ""

    /// A name made of a file's name: lowercase, other characters as `-`.
    let nameOfFile (file: string) =
        let stem =
            let slash = max (file.LastIndexOf '/') (file.LastIndexOf '\\')
            let name = file.Substring(slash + 1)
            let dot = name.LastIndexOf '.'
            if dot > 0 then name.Substring(0, dot) else name

        stem.ToLowerInvariant()
        |> String.map (fun c ->
            if Char.IsAsciiLetterLower c || Char.IsAsciiDigit c then
                c
            else
                '-')
        |> fun s -> s.Trim('-')

    let private seconds (json: Json) : Result<int64, string> =
        match json with
        | Json.Number _ ->
            match Codec.int64.Decode json with
            | Ok n when n >= 0L -> Ok n
            | _ -> Error "expected whole seconds, 0 or more"
        | Json.String text when text.Length > 1 ->
            let unit = text[text.Length - 1]

            match Int64.TryParse(text.Substring(0, text.Length - 1)), unit with
            | (true, n), 's' when n >= 0L -> Ok n
            | (true, n), 'm' when n >= 0L -> Ok(n * 60L)
            | (true, n), 'h' when n >= 0L -> Ok(n * 3600L)
            | _ -> Error $"expected seconds or a duration such as 90s, 20m, 2h; got {text}"
        | _ -> Error "expected seconds or a duration such as 90s, 20m, 2h"

    let private model (json: Json) : Result<ModelChoice option, string> =
        match json with
        | Json.Null -> Ok None
        | Json.String "inherit" -> Ok None
        | Json.String text when text.Contains '/' -> Ok(Some(ModelChoice.Ref text))
        | Json.String text when text.Trim() <> "" -> Ok(Some(ModelChoice.Role text))
        | Json.Object _ ->
            match Json.tryField "role" json, Json.tryField "model" json with
            | Some(Json.String role), None -> Ok(Some(ModelChoice.Role role))
            | None, Some(Json.String model) -> Ok(Some(ModelChoice.Ref model))
            | _ -> Error "expected { role: <role> } or { model: <provider>/<model> }"
        | _ -> Error "expected a role, a <provider>/<model>, or { role } or { model }"

    let private context (json: Json) : Result<ContextPolicy, string> =
        match json with
        | Json.Null
        | Json.String "fresh" -> Ok ContextPolicy.Fresh
        | Json.String "shared" -> Ok ContextPolicy.Shared
        | Json.Object _ ->
            match Json.tryField "resume" json with
            | Some(Json.String key) when key.Trim() <> "" -> Ok(ContextPolicy.Resume key)
            | _ -> Error "expected fresh, shared or { resume: <key> }"
        | _ -> Error "expected fresh, shared or { resume: <key> }"

    let private budget (json: Json) : Result<AgentBudget, string list> =
        match json with
        | Json.Null -> Ok AgentBudget.unlimited
        | Json.Object members ->
            let errors = ResizeArray<string>()
            let mutable result = AgentBudget.unlimited

            for name, value in members do
                match name with
                | "usd" ->
                    match Codec.decimal.Decode value with
                    | Ok usd when usd >= 0m -> result <- { result with Usd = Some usd }
                    | _ -> errors.Add "budget.usd: expected dollars, 0 or more"
                | "turns"
                | "steps" ->
                    match Codec.int.Decode value with
                    | Ok turns when turns >= 1 -> result <- { result with Turns = Some turns }
                    | _ -> errors.Add $"budget.{name}: expected a whole number, 1 or more"
                | "tokens" ->
                    match Codec.int64.Decode value with
                    | Ok tokens when tokens >= 1L -> result <- { result with Tokens = Some tokens }
                    | _ -> errors.Add "budget.tokens: expected a whole number, 1 or more"
                | "wall" ->
                    match seconds value with
                    | Ok wall -> result <- { result with Wall = Some wall }
                    | Error e -> errors.Add("budget.wall: " + e)
                | other -> errors.Add $"budget.{other}: unknown (usd, turns, tokens, wall)"

            if errors.Count = 0 then
                Ok result
            else
                Error(List.ofSeq errors)
        | _ -> Error [ "budget: expected { usd, turns, tokens, wall }" ]

    let private strings (field: string) (json: Json) : Result<string list, string> =
        match json with
        | Json.Null -> Ok []
        | Json.String text ->
            Ok(
                text.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
                |> List.ofArray
            )
        | Json.Array items ->
            items
            |> List.map (fun item ->
                match item with
                | Json.String s -> Ok s
                | other -> Error $"{field}: expected strings, got {Json.serialize other}")
            |> List.fold
                (fun acc item ->
                    match acc, item with
                    | Ok list, Ok s -> Ok(list @ [ s ])
                    | Error e, _ -> Error e
                    | _, Error e -> Error e)
                (Ok [])
        | _ -> Error $"{field}: expected a list"

    let private known =
        set
            [
                "name"
                "description"
                "input"
                "output"
                "model"
                "capabilities"
                "sandbox"
                "context"
                "budget"
                "ensure"
                "instructions"
            ]

    /// An agent from its JSON form (frontmatter, or a contribution with `instructions`): `name` defaults to
    /// `fallbackName`, `instructions` to `body`. The errors say every member that does not fit.
    let ofJson
        (source: AgentSource)
        (fallbackName: string)
        (body: string)
        (json: Json)
        : Result<AgentDef, string list> =
        match json with
        | Json.Object members ->
            let errors = ResizeArray<string>()

            let field name =
                Json.tryField name json |> Option.defaultValue Json.Null

            for name, _ in members do
                if not (known.Contains name) then
                    errors.Add $"{name}: unknown member"

            let text name =
                match field name with
                | Json.Null -> None
                | Json.String s when s.Trim() <> "" -> Some(s.Trim())
                | other ->
                    errors.Add $"{name}: expected text, got {Json.serialize other}"
                    None

            let name = text "name" |> Option.defaultValue fallbackName

            if not (isName name) then
                errors.Add $"name: {Json.quote name} is not an agent's name (lowercase letters, digits and -)"

            let description =
                match text "description" with
                | Some d -> d
                | None ->
                    errors.Add "description: required"
                    ""

            let input = text "input"
            let output = text "output"

            let model =
                match model (field "model") with
                | Ok m -> m
                | Error e ->
                    errors.Add("model: " + e)
                    None

            let capabilities =
                match field "capabilities" with
                | Json.Null -> None
                | value ->
                    match strings "capabilities" value with
                    | Ok caps ->
                        for c in caps do
                            if not (Capabilities.isKnown c) then
                                errors.Add $"capabilities: unknown capability {c}"

                        Some(caps |> List.filter Capabilities.isKnown)
                    | Error e ->
                        errors.Add e
                        None

            let sandbox =
                match field "sandbox" with
                | Json.Null -> SandboxOverrides.none
                | value ->
                    match SandboxOverrides.codec.Decode value with
                    | Ok s -> s
                    | Error issues ->
                        errors.Add("sandbox: " + Issue.render issues)
                        SandboxOverrides.none

            let context =
                match context (field "context") with
                | Ok c -> c
                | Error e ->
                    errors.Add("context: " + e)
                    ContextPolicy.Fresh

            let budget =
                match budget (field "budget") with
                | Ok b -> b
                | Error es ->
                    errors.AddRange es
                    AgentBudget.unlimited

            let ensure =
                match strings "ensure" (field "ensure") with
                | Ok e -> e
                | Error e ->
                    errors.Add e
                    []

            let instructions =
                match field "instructions" with
                | Json.String s when s.Trim() <> "" -> s.Trim()
                | _ -> body.Trim()

            if instructions = "" then
                errors.Add "instructions: required (the Markdown body)"

            if errors.Count > 0 then
                Error(List.ofSeq errors)
            else
                Ok
                    {
                        Name = name
                        Description = description
                        Input = input
                        Output = output
                        Model = model
                        Capabilities = capabilities
                        Sandbox = sandbox
                        Context = context
                        Budget = budget
                        Ensure = ensure
                        Instructions = instructions
                        Source = source
                    }
        | _ -> Error [ "expected a map of members" ]

    /// An agent from a Markdown file: frontmatter and body.
    let ofMarkdown (source: AgentSource) (file: string) (text: string) : Result<AgentDef, string list> =
        match Frontmatter.read text with
        | Error e -> Error [ "frontmatter: " + e ]
        | Ok(json, body) -> ofJson source (nameOfFile file) body json

    /// An agent's JSON form (what `ofJson` reads back, with the instructions in it).
    let toJson (agent: AgentDef) : Json =
        let opt name value =
            match value with
            | Some v -> [ name, v ]
            | None -> []

        let budget =
            [
                agent.Budget.Usd |> Option.map (fun v -> "usd", Json.decimal v)
                agent.Budget.Turns |> Option.map (fun v -> "turns", Json.int v)
                agent.Budget.Tokens |> Option.map (fun v -> "tokens", Json.int64 v)
                agent.Budget.Wall |> Option.map (fun v -> "wall", Json.int64 v)
            ]
            |> List.choose id

        Json.Object(
            [ "name", Json.String agent.Name; "description", Json.String agent.Description ]
            @ opt "input" (agent.Input |> Option.map Json.String)
            @ opt "output" (agent.Output |> Option.map Json.String)
            @ opt
                "model"
                (agent.Model
                 |> Option.map (fun m ->
                     match m with
                     | ModelChoice.Role role -> Json.Object [ "role", Json.String role ]
                     | ModelChoice.Ref model -> Json.Object [ "model", Json.String model ]))
            @ opt "capabilities" (agent.Capabilities |> Option.map (List.map Json.String >> Json.Array))
            @ (if agent.Sandbox = SandboxOverrides.none then
                   []
               else
                   [ "sandbox", SandboxOverrides.codec.Encode agent.Sandbox ])
            @ (match agent.Context with
               | ContextPolicy.Fresh -> []
               | ContextPolicy.Shared -> [ "context", Json.String "shared" ]
               | ContextPolicy.Resume key -> [ "context", Json.Object [ "resume", Json.String key ] ])
            @ (if budget.IsEmpty then
                   []
               else
                   [ "budget", Json.Object budget ])
            @ (if agent.Ensure.IsEmpty then
                   []
               else
                   [ "ensure", Json.Array(agent.Ensure |> List.map Json.String) ])
            @ [ "instructions", Json.String agent.Instructions ]
        )
