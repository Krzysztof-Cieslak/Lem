namespace Lem.Workflows

open System
open System.Text.RegularExpressions
open Lem.Contracts
open Lem.Runs

/// Reading the workflow IR from JSON (spec §8.4: every authoring form compiles to it).
[<RequireQualifiedAccess>]
module Ir =
    /// Top-level members of later tasks, refused with the task that adds them.
    let private laterTop =
        [
            "on", "triggers (T404)"
            "isolation", "isolation (T304d)"
            "triggers", "triggers (T404)"
        ]

    let private top =
        [
            "name"
            "description"
            "inputs"
            "budget"
            "instructions"
            "nodes"
            "result"
            "command"
            "types"
            "outputs"
            "script"
        ]

    /// Node kinds of later tasks.
    let private laterKinds = [ "decide", "judgments (T402)" ]

    let private nodeFields =
        [
            "title"
            "needs"
            "when"
            "budget"
            "retry"
            "continueOnError"
            "run"
            "agent"
            "input"
            "context"
            "goal"
            "fanOut"
            "loop"
            "sub"
            "isolation"
            "node"
            "settings"
            "env"
            "output"
            "wait"
            "script"
        ]

    /// Names a body's nodes cannot take: what a body's scope already holds.
    let reserved =
        [
            "inputs"
            "item"
            "index"
            "iteration"
            "previous"
            "result"
            // An isolated fan-out item's own steps (T304d).
            "isolate"
            "patch"
            "merge"
            "cleanup"
            "resolve"
        ]

    let private laterNodeFields: (string * string) list = []

    let private idPattern =
        Regex("^[A-Za-z_][A-Za-z0-9_-]*$", RegexOptions.CultureInvariant)

    /// Whether a name can be a node's or an input's id.
    let isId (name: string) =
        idPattern.IsMatch name && name <> "inputs"

    let private inputType (name: string) : InputType option =
        match name with
        | "string" -> Some InputType.String
        | "number" -> Some InputType.Number
        | "integer" -> Some InputType.Integer
        | "boolean" -> Some InputType.Boolean
        | "object" -> Some InputType.Object
        | "array" -> Some InputType.Array
        | "any" -> Some InputType.Any
        | _ -> None

    let private input (name: string) (json: Json) : Result<InputSpec, string list> =
        let at = $"inputs.{name}"

        match json with
        | Json.String t ->
            match inputType t with
            | Some t ->
                Ok
                    {
                        Name = name
                        Type = t
                        Description = None
                        Default = None
                    }
            | None ->
                Error
                    [
                        $"{at}: unknown type {t} (string, number, integer, boolean, object, array, any)"
                    ]
        | Json.Object _ ->
            let t =
                match Json.tryField "type" json with
                | Some(Json.String t) -> inputType t
                | None -> Some InputType.Any
                | _ -> None

            match t with
            | None -> Error [ $"{at}: type is one of string, number, integer, boolean, object, array, any" ]
            | Some t ->
                Ok
                    {
                        Name = name
                        Type = t
                        Description =
                            match Json.tryField "description" json with
                            | Some(Json.String d) -> Some d
                            | _ -> None
                        Default =
                            match Json.tryField "default" json with
                            | Some Json.Null
                            | None -> None
                            | Some d -> Some d
                    }
        | _ -> Error [ $"{at}: a type name or {{type, description, default}}" ]

    let private budget (at: string) (json: Json) : Result<Budget, string list> =
        Codecs.budget.Decode json
        |> Result.mapError (fun issues -> [ $"{at}: {Issue.render issues}" ])

    /// A script node (T407c): `{language: "typescript", code, input?}`, the code the body of
    /// `async (input) => { ... }`; or in another language (T407da) `{language, code, input?, source}`, `code`
    /// the name of the function (the step id) the script at `source.path` defines, `source.digest` the
    /// SHA-256 of its text (`sha256:<hex>`). `script.input` is the JSON Schema of its input, the node's
    /// `input` (templates) the value. Whether a runtime serves the language is checked by validation.
    let private scriptNode (at: string) (script: Json) (input: Json) (problems: ResizeArray<string>) : NodeKind option =
        let members =
            match script with
            | Json.Object members -> members
            | _ -> []

        let language =
            match Json.tryField "language" script with
            | Some(Json.String s) when s.Trim() <> "" -> Some s
            | _ -> None

        let allowed =
            if language = Some "typescript" || language.IsNone then
                [ "language"; "code"; "input" ]
            else
                [ "language"; "code"; "input"; "source" ]

        for k, _ in members do
            if not (List.contains k allowed) then
                problems.Add $"""{at}.script: unknown member {k} ({String.concat ", " allowed})"""

        let text (name: string) =
            match Json.tryField name script with
            | None -> None
            | Some(Json.String s) when s.Trim() <> "" -> Some s
            | Some _ ->
                problems.Add $"{at}.script.{name}: text"
                None

        let inputType =
            match Json.tryField "input" script with
            | None -> None
            | Some(Json.Object _ as schema) -> Some schema
            | Some _ ->
                problems.Add $"{at}.script.input: the JSON Schema of its input"
                None

        let code = text "code"

        match text "language" with
        | None ->
            problems.Add $"{at}.script.language: the code's language (typescript, or one a workflow format serves)"
            None
        | Some "typescript" ->
            match code with
            | None ->
                problems.Add $"{at}.script.code: the TypeScript, the body of async (input) => {{ ... }}"
                None
            | Some code ->
                Some(
                    NodeKind.Script
                        {
                            Language = "typescript"
                            Code = code
                            Source = None
                            InputType = inputType
                            Input = input
                        }
                )
        | Some language ->
            let source =
                match Json.tryField "source" script with
                | Some(Json.Object _ as s) ->
                    match Json.tryField "path" s, Json.tryField "digest" s with
                    | Some(Json.String path), Some(Json.String digest) when
                        path.Trim() <> ""
                        && Text.RegularExpressions.Regex.IsMatch(digest, "^sha256:[0-9a-fA-F]{64}$")
                        ->
                        Some { Path = path; Digest = digest }
                    | _ ->
                        problems.Add
                            $"{at}.script.source: {{path, digest}}, the script's path and the SHA-256 of its text (sha256:<hex>)"

                        None
                | _ ->
                    problems.Add $"{at}.script.source: {{path, digest}}, the script that defines {language} function"
                    None

            if code.IsNone then
                problems.Add $"{at}.script.code: the name of the function the script defines"

            match code, source with
            | Some code, Some source ->
                Some(
                    NodeKind.Script
                        {
                            Language = language
                            Code = code
                            Source = Some source
                            InputType = inputType
                            Input = input
                        }
                )
            | _ -> None

    let rec private node (id: string) (json: Json) : Result<Node, string list> =
        match json with
        | Json.Object fields ->
            let at = $"nodes.{id}"

            let has name =
                fields |> List.exists (fun (k, _) -> k = name)

            let field name = Json.tryField name json

            let problems = ResizeArray<string>()

            if not (isId id) then
                problems.Add $"{at}: a node's id is letters, digits, _ and - (starting with a letter or _), not inputs"

            for k, _ in fields do
                match List.tryFind (fun (name, _) -> name = k) laterNodeFields with
                | Some(_, task) -> problems.Add $"{at}.{k}: {task} is not built yet"
                | None when List.contains k nodeFields -> ()
                | None when List.exists (fun (name, _) -> name = k) laterKinds -> ()
                | None -> problems.Add $"{at}: unknown member {k}"

            let kinds =
                [ "run"; "agent"; "goal"; "fanOut"; "loop"; "sub"; "node"; "wait"; "script" ]
                @ (laterKinds |> List.map fst)
                |> List.filter has
                // An agent or script node's `output` names its type (T304e, T407c), not a safe output.
                |> List.filter (fun k -> not (k = "output" && (has "agent" || has "script")))

            let kind =
                match kinds with
                | [ "run" ] ->
                    match field "run" with
                    | Some(Json.String command) when command.Trim() <> "" -> Some(NodeKind.Run command)
                    | _ ->
                        problems.Add $"{at}.run: a command line"
                        None
                | [ "agent" ] ->
                    let context =
                        match field "context" with
                        | None
                        | Some(Json.String "fresh") -> Some AgentContext.Fresh
                        | Some(Json.String "shared") ->
                            problems.Add $"{at}.context: shared needs a calling session; a workflow has none"
                            None
                        | Some ctx ->
                            match Json.tryField "resume" ctx with
                            | Some(Json.String node) -> Some(AgentContext.Resume node)
                            | _ ->
                                problems.Add $"{at}.context: fresh or {{resume: <node>}}"
                                None

                    match field "agent", context with
                    | Some(Json.String agent), Some context when agent.Trim() <> "" ->
                        Some(NodeKind.Agent(agent, field "input" |> Option.defaultValue Json.Null, context))
                    | Some(Json.String _), _
                    | Some _, _
                    | None, _ ->
                        if context.IsSome then
                            problems.Add $"{at}.agent: an agent's name"

                        None
                | [ "goal" ] ->
                    match field "goal" with
                    | Some(Json.Object _ as goal) -> Some(NodeKind.Goal goal)
                    | Some(Json.String objective) ->
                        problems.Add
                            $"{at}.goal: a goal object ({{objective, verify, …}}), not only its objective {Json.quote objective}"

                        None
                    | _ ->
                        problems.Add $"{at}.goal: a goal object"
                        None
                | [ "fanOut" ] ->
                    match field "fanOut" with
                    | Some(Json.Object _ as f) ->
                        let items =
                            match Json.tryField "items" f with
                            | Some(Json.String s) when s.Trim() <> "" -> Some s
                            | _ ->
                                problems.Add
                                    $"{at}.fanOut.items: an expression giving a list, e.g. ${{{{ plan.steps }}}}"

                                None

                        let count (name: string) (fallback: int) (low: int) (high: int) =
                            match Json.tryField name f with
                            | None -> fallback
                            | Some(Json.Number n) when
                                (JsonNumber.tryToInt n |> Option.exists (fun v -> v >= low && v <= high))
                                ->
                                (JsonNumber.tryToInt n).Value
                            | Some _ ->
                                problems.Add $"{at}.fanOut.{name}: a number from {low} to {high}"
                                fallback

                        let join =
                            match Json.tryField "join" f with
                            | None
                            | Some(Json.String "all") -> Join.All
                            | Some(Json.String "any") -> Join.Any
                            | Some j ->
                                match Json.tryField "atLeast" j with
                                | Some(Json.Number n) when (JsonNumber.tryToInt n |> Option.exists (fun v -> v >= 1)) ->
                                    Join.AtLeast (JsonNumber.tryToInt n).Value
                                | _ ->
                                    problems.Add $"{at}.fanOut.join: all, any or {{atLeast: n}}"
                                    Join.All

                        for k, _ in
                            (match f with
                             | Json.Object fs -> fs
                             | _ -> []) do
                            if
                                not (
                                    List.contains
                                        k
                                        [ "items"; "node"; "nodes"; "result"; "concurrency"; "maxItems"; "join" ]
                                )
                            then
                                problems.Add $"{at}.fanOut: unknown member {k}"

                        let concurrency = count "concurrency" 4 1 64
                        let maxItems = count "maxItems" 50 1 1000

                        match items, body $"{at}.fanOut" f problems with
                        | Some items, Some b ->
                            Some(
                                NodeKind.FanOut
                                    {
                                        Items = items
                                        Body = b
                                        Concurrency = concurrency
                                        MaxItems = maxItems
                                        Join = join
                                    }
                            )
                        | _ -> None
                    | _ ->
                        problems.Add $"{at}.fanOut: {{items, node}} or {{items, nodes, result}}"
                        None
                | [ "loop" ] ->
                    match field "loop" with
                    | Some(Json.Object _ as l) ->
                        for k, _ in
                            (match l with
                             | Json.Object fs -> fs
                             | _ -> []) do
                            if not (List.contains k [ "until"; "max"; "node"; "nodes"; "result" ]) then
                                problems.Add $"{at}.loop: unknown member {k}"

                        let until =
                            match Json.tryField "until" l with
                            | Some(Json.String s) when s.Trim() <> "" -> Some s
                            | _ ->
                                problems.Add $"{at}.loop.until: an expression that ends the loop when true"
                                None

                        let max =
                            match Json.tryField "max" l with
                            | None -> 3
                            | Some(Json.Number n) when
                                (JsonNumber.tryToInt n |> Option.exists (fun v -> v >= 1 && v <= 50))
                                ->
                                (JsonNumber.tryToInt n).Value
                            | Some _ ->
                                problems.Add $"{at}.loop.max: a number from 1 to 50"
                                3

                        match until, body $"{at}.loop" l problems with
                        | Some until, Some b -> Some(NodeKind.Loop { Body = b; Until = until; Max = max })
                        | _ -> None
                    | _ ->
                        problems.Add $"{at}.loop: {{until, max, node}} or {{until, max, nodes, result}}"
                        None
                | [ "sub" ] ->
                    match field "sub" with
                    | Some(Json.Object _ as s) ->
                        match Json.tryField "workflow" s with
                        | Some(Json.Object _ as w) ->
                            Some(NodeKind.Sub(w, Json.tryField "inputs" s |> Option.defaultValue (Json.Object [])))
                        // A workflow of the catalog, by name (T305a).
                        | Some(Json.String name) when name.Trim() <> "" ->
                            Some(
                                NodeKind.Sub(
                                    Json.String name,
                                    Json.tryField "inputs" s |> Option.defaultValue (Json.Object [])
                                )
                            )
                        | _ ->
                            problems.Add $"{at}.sub.workflow: a workflow"
                            None
                    | _ ->
                        problems.Add $"{at}.sub: {{workflow, inputs}}"
                        None
                | [ "wait" ] ->
                    let seconds (name: string) (gate: Json) =
                        match Json.tryField name gate with
                        | None -> Ok None
                        | Some(Json.Number n) when
                            (JsonNumber.tryToInt n |> Option.exists (fun v -> v >= 1 && v <= 31_536_000))
                            ->
                            Ok(JsonNumber.tryToInt n)
                        | Some _ -> Error $"{at}.wait.{name}: whole seconds, from 1 to a year"

                    match field "wait" with
                    | Some(Json.Object members as gate) ->
                        for k, _ in members do
                            if not (List.contains k [ "approval"; "timeout"; "seconds"; "until" ]) then
                                problems.Add $"{at}.wait.{k}: unknown (approval and timeout, seconds, or until)"

                        match
                            Json.tryField "approval" gate,
                            seconds "timeout" gate,
                            seconds "seconds" gate,
                            Json.tryField "until" gate
                        with
                        | Some(Json.String question), Ok timeout, Ok None, None when question.Trim() <> "" ->
                            Some(NodeKind.Wait(WaitGate.Approval(question, timeout)))
                        | None, Ok None, Ok(Some s), None -> Some(NodeKind.Wait(WaitGate.Timer(Some s, None)))
                        | None, Ok None, Ok None, Some(Json.String until) ->
                            match
                                DateTimeOffset.TryParse(
                                    until,
                                    Globalization.CultureInfo.InvariantCulture,
                                    Globalization.DateTimeStyles.AssumeUniversal
                                )
                            with
                            | true, _ -> Some(NodeKind.Wait(WaitGate.Timer(None, Some until)))
                            | _ ->
                                problems.Add $"{at}.wait.until: an instant (RFC 3339, e.g. 2026-12-01T09:00:00Z)"
                                None
                        | _, Error e, _, _
                        | _, _, Error e, _ ->
                            problems.Add e
                            None
                        | _ ->
                            problems.Add
                                $"{at}.wait: one of {{approval: <question>, timeout?: <seconds>}}, {{seconds: <n>}} or {{until: <instant>}}"

                            None
                    | _ ->
                        problems.Add $"{at}.wait: {{approval, timeout?}}, {{seconds}} or {{until}}"
                        None
                | [ "node" ] ->
                    match field "node" with
                    | Some(Json.String kind) when kind.Trim() <> "" ->
                        Some(NodeKind.Ext(kind, field "settings" |> Option.defaultValue (Json.Object [])))
                    | _ ->
                        problems.Add $"{at}.node: the name of an extension's node kind (<id> or <extension>/<id>)"
                        None
                | [ "script" ] ->
                    match field "script" with
                    | Some(Json.Object _ as s) ->
                        scriptNode at s (field "input" |> Option.defaultValue Json.Null) problems
                    | _ ->
                        problems.Add
                            $"{at}.script: {{language: typescript, code, input?}} or {{language, code, input?, source}}"

                        None
                | [ later ] ->
                    let task = laterKinds |> List.find (fun (k, _) -> k = later) |> snd
                    problems.Add $"{at}: {task} are not built yet"
                    None
                | [] ->
                    problems.Add $"{at}: names no kind (run, agent, goal, fanOut, loop, sub, node, wait or script)"
                    None
                | many ->
                    problems.Add $"""{at}: names several kinds ({String.concat ", " many})"""
                    None

            if has "settings" && not (has "node") then
                problems.Add $"{at}.settings: only extension nodes (node) take settings"

            if has "input" && not (has "agent" || has "script") then
                problems.Add $"{at}.input: only agent and script nodes take an input"

            if has "context" && not (has "agent") then
                problems.Add $"{at}.context: only agent nodes have a context"

            if has "isolation" && has "script" then
                problems.Add $"{at}.isolation: a script node works in no workspace copy; isolate the nodes it reads"

            let needs =
                match field "needs" with
                | None -> []
                | Some(Json.String n) -> [ n ]
                | Some(Json.Array items) ->
                    items
                    |> List.choose (fun item ->
                        match item with
                        | Json.String n -> Some n
                        | _ ->
                            problems.Add $"{at}.needs: node ids"
                            None)
                | Some _ ->
                    problems.Add $"{at}.needs: a node id or a list of them"
                    []

            let text name =
                match field name with
                | None -> None
                | Some(Json.String s) -> Some s
                | Some _ ->
                    problems.Add $"{at}.{name}: text"
                    None

            let retry =
                match field "retry" with
                | None -> 0
                | Some(Json.Number n) when (JsonNumber.tryToInt n |> Option.exists (fun r -> r >= 0 && r <= 10)) ->
                    (JsonNumber.tryToInt n).Value
                | Some _ ->
                    problems.Add $"{at}.retry: a number from 0 to 10"
                    0

            let continueOnError =
                match field "continueOnError" with
                | None -> false
                | Some(Json.Bool b) -> b
                | Some _ ->
                    problems.Add $"{at}.continueOnError: true or false"
                    false

            let nodeBudget =
                match field "budget" with
                | None -> None
                | Some json ->
                    match budget $"{at}.budget" json with
                    | Ok b -> Some b
                    | Error es ->
                        problems.AddRange es
                        None

            // An agent or script node's output type (T304e, T407c): a type the workflow declares, by name (resolved once the
            // workflow's types are read), or a JSON Schema given here.
            let output =
                match field "output" with
                | None -> None
                | Some _ when not (has "agent" || has "script") ->
                    problems.Add
                        $"{at}.output: only agent and script nodes have an output type; safe outputs are the workflow's `outputs` (T405)"

                    None
                | Some(Json.String name) when name.Trim() <> "" -> Some(name, Json.Null)
                | Some(Json.Object _ as schema) ->
                    let typeName =
                        match Json.tryField "title" schema with
                        | Some(Json.String t) when t.Trim() <> "" -> t
                        | _ -> id + "Output"

                    Some(typeName, schema)
                | Some _ ->
                    problems.Add $"{at}.output: a type the workflow declares (types), or a JSON Schema"
                    None

            // The environment it works in (T304f): a spec of config, by name.
            let env =
                match field "env" with
                | None -> None
                | Some(Json.String name) when name.Trim() <> "" -> Some(name.Trim())
                | Some _ ->
                    problems.Add $"{at}.env: the name of an environment spec (host or project config)"
                    None

            let isolation =
                let shape =
                    "a provider's name (\"worktree\"), or {provider, settings, resolver, merge: \"apply\" | \"none\"}"

                match field "isolation" with
                | None -> None
                | Some(Json.String provider) when provider.Trim() <> "" ->
                    Some
                        {
                            Provider = provider
                            Settings = Json.Null
                            Resolver = None
                            Merge = true
                        }
                | Some(Json.Object members as i) ->
                    for k, _ in members do
                        if not (List.contains k [ "provider"; "settings"; "resolver"; "merge" ]) then
                            problems.Add $"{at}.isolation: unknown member {k}"

                    let provider =
                        match Json.tryField "provider" i with
                        | Some(Json.String p) when p.Trim() <> "" -> Some p
                        | _ ->
                            problems.Add $"{at}.isolation.provider: a workspace-copy provider's name (\"worktree\")"
                            None

                    let resolver =
                        match Json.tryField "resolver" i with
                        | None -> None
                        | Some(Json.String agent) when agent.Trim() <> "" -> Some agent
                        | Some _ ->
                            problems.Add $"{at}.isolation.resolver: an agent's name"
                            None

                    let merge =
                        match Json.tryField "merge" i with
                        | None
                        | Some(Json.String "apply") -> true
                        | Some(Json.String "none") -> false
                        | Some _ ->
                            problems.Add $"{at}.isolation.merge: apply or none"
                            true

                    provider
                    |> Option.map (fun provider ->
                        {
                            Provider = provider
                            Settings = Json.tryField "settings" i |> Option.defaultValue Json.Null
                            Resolver = resolver
                            Merge = merge
                        })
                | Some _ ->
                    problems.Add $"{at}.isolation: {shape}"
                    None

            match kind with
            | Some kind when problems.Count = 0 ->
                Ok
                    {
                        Id = id
                        Title = text "title"
                        Kind = kind
                        Needs = needs
                        When = text "when"
                        Budget = nodeBudget
                        Retry = retry
                        ContinueOnError = continueOnError
                        Isolation = isolation
                        Output = output
                        Env = env
                    }
            | _ -> Error(List.ofSeq problems)
        | _ -> Error [ $"nodes.{id}: an object" ]

    /// A fan-out's or a loop's body: one node (`node`), or nodes and a result.
    and private body (at: string) (json: Json) (problems: ResizeArray<string>) : Body option =
        let nested (id: string) (value: Json) =
            if List.contains id reserved then
                problems.Add $"{at}.nodes.{id}: a body's node cannot be named {id}"
                None
            else
                match node id value with
                | Ok n -> Some n
                | Error es ->
                    for e in es do
                        problems.Add $"{at}.{e}"

                    None

        match Json.tryField "node" json, Json.tryField "nodes" json with
        | Some(Json.Object _ as one), None ->
            nested "body" one
            |> Option.map (fun n ->
                {
                    Nodes = [ n ]
                    Result = Json.tryField "result" json
                })
        | None, Some(Json.Object items) when not items.IsEmpty ->
            for k, count in List.countBy fst items do
                if count > 1 then
                    problems.Add $"{at}.nodes.{k}: two nodes have this id"

            let nodes = items |> List.map (fun (k, v) -> nested k v)

            if nodes |> List.forall Option.isSome then
                Some
                    {
                        Nodes = nodes |> List.choose id
                        Result = Json.tryField "result" json
                    }
            else
                None
        | _ ->
            problems.Add $"{at}: a body: node, or nodes (and result)"
            None

    let private noLimits: Budget =
        {
            Usd = None
            Tokens = None
            Steps = None
            WallSeconds = None
        }

    /// Reads a workflow from its JSON; the problems say where and what.
    let parse (json: Json) : Result<Workflow, string list> =
        match json with
        | Json.Object fields ->
            let problems = ResizeArray<string>()

            for k, _ in fields do
                match List.tryFind (fun (name, _) -> name = k) laterTop with
                | Some(_, task) -> problems.Add $"{k}: {task} is not built yet"
                | None when List.contains k top -> ()
                | None -> problems.Add $"""unknown member {k} (known: {String.concat ", " top})"""

            let name =
                match Json.tryField "name" json with
                | Some(Json.String n) when n.Trim() <> "" -> n
                | _ ->
                    problems.Add "name: the workflow's name"
                    ""

            let text name =
                match Json.tryField name json with
                | Some(Json.String s) -> Some s
                | None -> None
                | Some _ ->
                    problems.Add $"{name}: text"
                    None

            let inputs =
                match Json.tryField "inputs" json with
                | None -> []
                | Some(Json.Object items) ->
                    items
                    |> List.choose (fun (k, v) ->
                        if not (isId k) then
                            problems.Add $"inputs.{k}: an input's name is letters, digits, _ and -"
                            None
                        else
                            match input k v with
                            | Ok i -> Some i
                            | Error es ->
                                problems.AddRange es
                                None)
                | Some _ ->
                    problems.Add "inputs: an object of inputs by name"
                    []

            let workflowBudget =
                match Json.tryField "budget" json with
                | None -> noLimits
                | Some b ->
                    match budget "budget" b with
                    | Ok b -> b
                    | Error es ->
                        problems.AddRange es
                        noLimits

            // A plain-code workflow (T403): `script: {language: "typescript", code, path?}`.
            let script =
                match Json.tryField "script" json with
                | None -> None
                | Some(Json.Object _ as s) ->
                    match Json.tryField "language" s, Json.tryField "code" s with
                    | Some(Json.String "typescript"), Some(Json.String code) when code.Trim() <> "" ->
                        Some
                            {
                                Language = "typescript"
                                Code = code
                                Path =
                                    match Json.tryField "path" s with
                                    | Some(Json.String p) -> Some p
                                    | _ -> None
                            }
                    | Some(Json.String other), _ when other <> "typescript" ->
                        problems.Add $"script.language: typescript (not {other})"
                        None
                    | _ ->
                        problems.Add "script: {language: \"typescript\", code}"
                        None
                | Some _ ->
                    problems.Add "script: {language: \"typescript\", code}"
                    None

            let nodes =
                match Json.tryField "nodes" json with
                | None when script.IsSome -> []
                | Some _ when script.IsSome ->
                    problems.Add "nodes: a workflow with a script has no nodes (its `lem.*` calls are its steps)"
                    []
                | Some(Json.Object []) ->
                    problems.Add "nodes: a workflow needs at least one node"
                    []
                | Some(Json.Object items) ->
                    let ids = items |> List.map fst

                    for id, count in List.countBy id ids do
                        if count > 1 then
                            problems.Add $"nodes.{id}: two nodes have this id"

                    items
                    |> List.choose (fun (k, v) ->
                        match node k v with
                        | Ok n -> Some n
                        | Error es ->
                            problems.AddRange es
                            None)
                | _ ->
                    problems.Add "nodes: an object of nodes by id"
                    []

            // Safe outputs (T405): `outputs: {<kind>: true | {max, target, staged, approval}}`.
            let outputs =
                match Json.tryField "outputs" json with
                | None -> []
                | Some(Json.Object declared) ->
                    declared
                    |> List.choose (fun (kind, value) ->
                        let at = $"outputs.{kind}"

                        let decl =
                            {
                                Kind = kind
                                Max = 1
                                Target = None
                                Staged = false
                                Approval = false
                            }

                        match value with
                        | Json.Bool true -> Some decl
                        | Json.Object members ->
                            let mutable decl = decl

                            for k, v in members do
                                match k, v with
                                | "max", Json.Number n when
                                    (JsonNumber.tryToInt n |> Option.exists (fun m -> m >= 1 && m <= 50))
                                    ->
                                    decl <-
                                        { decl with
                                            Max = (JsonNumber.tryToInt n).Value
                                        }
                                | "max", _ -> problems.Add $"{at}.max: from 1 to 50"
                                | "target", Json.String t when t.Trim() <> "" ->
                                    decl <- { decl with Target = Some(t.Trim()) }
                                | "target", _ -> problems.Add $"{at}.target: host/owner/repo, e.g. github.com/acme/app"
                                | "staged", Json.Bool b -> decl <- { decl with Staged = b }
                                | "approval", Json.Bool b -> decl <- { decl with Approval = b }
                                | ("staged" | "approval"), _ -> problems.Add $"{at}.{k}: true or false"
                                | _ -> problems.Add $"{at}.{k}: unknown (max, target, staged, approval)"

                            Some decl
                        | _ ->
                            problems.Add $"{at}: true, or {{max, target, staged, approval}}"
                            None)
                | Some _ ->
                    problems.Add "outputs: safe outputs by kind, e.g. {\"create-pull-request\": {\"max\": 1}}"
                    []

            // The workflow's types (T304e): JSON Schemas by name, for its agents' outputs.
            let types =
                match Json.tryField "types" json with
                | None -> []
                | Some(Json.Object declared) ->
                    declared
                    |> List.choose (fun (typeName, schema) ->
                        match schema with
                        | Json.Object _ -> Some(typeName, schema)
                        | _ ->
                            problems.Add $"types.{typeName}: a JSON Schema (an object)"
                            None)
                | Some _ ->
                    problems.Add "types: JSON Schemas by name"
                    []

            // Named outputs become their schemas, in bodies too.
            let rec resolve (at: string) (nodes: Node list) : Node list =
                nodes
                |> List.map (fun n ->
                    let n =
                        match n.Output with
                        | Some(typeName, Json.Null) ->
                            match types |> List.tryFind (fun (t, _) -> t = typeName) with
                            | Some(_, schema) ->
                                { n with
                                    Output = Some(typeName, schema)
                                }
                            | None ->
                                let known = types |> List.map fst |> String.concat ", "

                                problems.Add $"{at}{n.Id}.output: no type {typeName} in types (declared: {known})"

                                n
                        | _ -> n

                    match n.Kind with
                    | NodeKind.FanOut f ->
                        { n with
                            Kind =
                                NodeKind.FanOut
                                    { f with
                                        Body =
                                            { f.Body with
                                                Nodes = resolve $"{at}{n.Id}.fanOut.nodes." f.Body.Nodes
                                            }
                                    }
                        }
                    | NodeKind.Loop l ->
                        { n with
                            Kind =
                                NodeKind.Loop
                                    { l with
                                        Body =
                                            { l.Body with
                                                Nodes = resolve $"{at}{n.Id}.loop.nodes." l.Body.Nodes
                                            }
                                    }
                        }
                    | _ -> n)

            let nodes = resolve "nodes." nodes

            if problems.Count > 0 then
                Error(List.ofSeq problems)
            else
                Ok
                    {
                        Name = name
                        Description = text "description"
                        Inputs = inputs
                        Budget = workflowBudget
                        Instructions = text "instructions"
                        Nodes = nodes
                        Types = types
                        Outputs = outputs
                        Script = script
                        Result = Json.tryField "result" json
                        Command =
                            match Json.tryField "command" json with
                            | Some(Json.Bool b) -> b
                            | _ -> false
                    }
        | _ -> Error [ "a workflow is a JSON object" ]

    /// Checks inputs given to a workflow against what it declares, with defaults filled in.
    let inputs (workflow: Workflow) (given: Json) : Result<Json, string list> =
        let given =
            match given with
            | Json.Object fields -> fields
            | _ -> []

        let problems = ResizeArray<string>()

        for k, _ in given do
            if not (workflow.Inputs |> List.exists (fun i -> i.Name = k)) then
                problems.Add $"inputs.{k}: the workflow takes no such input"

        let fits (t: InputType) (value: Json) =
            match t, value with
            | InputType.Any, _ -> true
            | InputType.String, Json.String _ -> true
            | InputType.Number, Json.Number _ -> true
            | InputType.Integer, Json.Number n -> JsonNumber.isInteger n
            | InputType.Boolean, Json.Bool _ -> true
            | InputType.Object, Json.Object _ -> true
            | InputType.Array, Json.Array _ -> true
            | _ -> false

        let values =
            workflow.Inputs
            |> List.choose (fun i ->
                match List.tryFind (fun (k, _) -> k = i.Name) given, i.Default with
                | Some(_, v), _ when fits i.Type v -> Some(i.Name, v)
                | Some(_, v), _ ->
                    problems.Add $"inputs.{i.Name}: a {i.Type}, not {Json.describe v}"
                    None
                | None, Some d -> Some(i.Name, d)
                | None, None ->
                    problems.Add $"inputs.{i.Name}: required"
                    None)

        if problems.Count > 0 then
            Error(List.ofSeq problems)
        else
            Ok(Json.Object values)
