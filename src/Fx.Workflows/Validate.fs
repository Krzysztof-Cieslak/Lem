namespace Fx.Workflows

open System
open Fx.Contracts
open Fx.Goals

/// Load-time validation (spec §8.3: typed edges): the graph, the expressions, and every path an
/// expression reads checked against the type of what it reads.
[<RequireQualifiedAccess>]
module Validate =
    let private schema (kind: SchemaKind) : Schema = { Kind = kind; Description = None }

    let private field (name: string) (kind: SchemaKind) : FieldSchema =
        {
            Name = name
            Schema = schema kind
            Presence = Presence.Required
        }

    let private objectOf (fields: FieldSchema list) =
        schema (
            SchemaKind.Object
                {
                    Fields = fields
                    UnknownFields = UnknownFields.Ignore
                }
        )

    let private text =
        SchemaKind.String
            {
                MinLength = None
                MaxLength = None
                Pattern = None
                Format = None
            }

    let private integer = SchemaKind.Integer { Minimum = None; Maximum = None }

    /// The value of a `run` node.
    let runValue: Schema =
        objectOf
            [
                field "exitCode" integer
                field "stdout" text
                field "stderr" text
                field "output" text
            ]

    /// The value of a `goal` node.
    let goalValue: Schema =
        objectOf [ field "checkpoint" text; field "iterations" integer; field "diff" text ]

    let private inputSchema (t: InputType) : Schema =
        match t with
        | InputType.String -> schema text
        | InputType.Number -> schema (SchemaKind.Number { Minimum = None; Maximum = None })
        | InputType.Integer -> schema integer
        | InputType.Boolean -> schema SchemaKind.Boolean
        | InputType.Object -> schema (SchemaKind.Map(schema SchemaKind.Any))
        | InputType.Array ->
            schema (
                SchemaKind.Array
                    {
                        Items = schema SchemaKind.Any
                        MinItems = None
                        MaxItems = None
                    }
            )
        | InputType.Any -> schema SchemaKind.Any

    let rec private kindName (s: Schema) : string =
        match s.Kind with
        | SchemaKind.Named named -> named.Name
        | SchemaKind.String _ -> "a string"
        | SchemaKind.Integer _
        | SchemaKind.Number _ -> "a number"
        | SchemaKind.Boolean -> "a boolean"
        | SchemaKind.Array _
        | SchemaKind.Tuple _ -> "an array"
        | SchemaKind.Object _
        | SchemaKind.Map _
        | SchemaKind.Union _ -> "an object"
        | SchemaKind.Enum _
        | SchemaKind.Const _ -> "a constant"
        | SchemaKind.Null -> "null"
        | _ -> "a value"

    /// Whether a path leads somewhere in a schema: `Ok` or why not.
    let rec checkPath (s: Schema) (segments: Segment list) : Result<unit, string> =
        match segments with
        | [] -> Ok()
        | segment :: rest ->
            match s.Kind, segment with
            | SchemaKind.Named named, _ ->
                checkPath named.Body segments
                |> Result.mapError (fun e ->
                    let ownField =
                        match named.Body.Kind, segment with
                        | SchemaKind.Object o, Segment.Field name ->
                            not (o.Fields |> List.exists (fun f -> f.Name = name))
                        | _ -> false

                    if ownField && e.StartsWith("an object ", StringComparison.Ordinal) then
                        named.Name + e.Substring("an object".Length)
                    else
                        e)
            | SchemaKind.Nullable inner, _ -> checkPath inner segments
            | SchemaKind.Any, _
            | SchemaKind.Ref _, _
            | SchemaKind.AnyOf _, _ -> Ok()
            | SchemaKind.Map value, Segment.Field _ -> checkPath value rest
            | SchemaKind.Object o, Segment.Field name ->
                match o.Fields |> List.tryFind (fun f -> f.Name = name) with
                | Some f -> checkPath f.Schema rest
                | None ->
                    let names = o.Fields |> List.map _.Name |> String.concat ", "
                    Error $"{kindName s} has no field {name} (its fields: {names})"
            | SchemaKind.Union u, Segment.Field name when name = u.Discriminator -> Ok()
            | SchemaKind.Union u, Segment.Field name ->
                match
                    u.Cases
                    |> List.collect (fun c -> c.Payload.Fields)
                    |> List.tryFind (fun f -> f.Name = name)
                with
                | Some f -> checkPath f.Schema rest
                | None -> Error $"{kindName s} has no field {name}"
            | SchemaKind.Array a, Segment.Index _ -> checkPath a.Items rest
            | SchemaKind.Tuple items, Segment.Index i when i < items.Length -> checkPath items[i] rest
            | _, Segment.Index i -> Error $"{kindName s} has no item [{i}]"
            | _, Segment.Field name -> Error $"{kindName s} has no field {name}"

    /// Every template string and condition of a node, by where it is.
    let private expressions (node: Node) : (string * Result<Expr list, string>) list =
        let holes (where: string) (results: Result<Part list, string> list) =
            let exprs =
                results
                |> List.map (
                    Result.map (
                        List.choose (fun p ->
                            match p with
                            | Part.Hole e -> Some e
                            | Part.Text _ -> None)
                    )
                )

            match
                exprs
                |> List.tryPick (fun r ->
                    match r with
                    | Error e -> Some e
                    | Ok _ -> None)
            with
            | Some e -> where, Error e
            | None ->
                where,
                Ok(
                    exprs
                    |> List.collect (fun r ->
                        match r with
                        | Ok es -> es
                        | Error _ -> [])
                )

        let at = $"nodes.{node.Id}"

        [
            match node.Kind with
            | NodeKind.Run command -> holes (at + ".run") [ Expr.template command ]
            | NodeKind.Agent(_, input, _) -> holes (at + ".input") (Expr.templates input)
            | NodeKind.Goal goal -> holes (at + ".goal") (Expr.templates goal)
            match node.When with
            | Some w -> at + ".when", Expr.condition w |> Result.map List.singleton
            | None -> ()
        ]

    /// The value a node gives, as a schema.
    let private valueOf (catalogs: Catalogs) (node: Node) : Schema =
        let value =
            match node.Kind with
            | NodeKind.Run _ -> runValue
            | NodeKind.Goal _ -> goalValue
            | NodeKind.Agent(agent, _, _) -> catalogs.AgentOutput agent |> Option.defaultValue (schema SchemaKind.Any)

        // A node that may fail without failing the workflow gives `{error}` then.
        if node.ContinueOnError then
            let error =
                {
                    Name = "error"
                    Schema = schema text
                    Presence = Presence.Optional
                }

            let rec withError (s: Schema) =
                match s.Kind with
                | SchemaKind.Named named -> withError named.Body
                | SchemaKind.Object o -> schema (SchemaKind.Object { o with Fields = o.Fields @ [ error ] })
                | _ -> schema SchemaKind.Any

            withError value
        else
            value

    /// Checks a workflow: `Ok` with its plan, or every problem found.
    let workflow (catalogs: Catalogs) (workflow: Workflow) : Result<Plan, string list> =
        let problems = ResizeArray<string>()
        let ids = workflow.Nodes |> List.map _.Id |> Set.ofList
        let byId = workflow.Nodes |> List.map (fun n -> n.Id, n) |> Map.ofList

        // Where a path leads, checked against the type of its root.
        let reference (where: string) (self: string option) (root: string, segments: Segment list) : string option =
            if root = "inputs" then
                match segments with
                | Segment.Field name :: rest ->
                    match workflow.Inputs |> List.tryFind (fun i -> i.Name = name) with
                    | None -> problems.Add $"{where}: inputs.{name} is not an input of the workflow"
                    | Some i ->
                        match checkPath (inputSchema i.Type) rest with
                        | Ok() -> ()
                        | Error why -> problems.Add $"{where}: inputs.{name}: {why}"
                | _ -> problems.Add $"{where}: name an input (inputs.<name>)"

                None
            elif Some root = self then
                problems.Add $"{where}: a node cannot read its own value"
                None
            else
                match byId.TryFind root with
                | None ->
                    let known = "inputs" :: (workflow.Nodes |> List.map _.Id) |> String.concat ", "
                    problems.Add $"{where}: unknown name {root} (known: {known})"
                    None
                | Some target ->
                    match checkPath (valueOf catalogs target) segments with
                    | Ok() -> ()
                    | Error why ->
                        let path = root + (segments |> List.map string |> String.concat "")
                        problems.Add $"{where}: {path}: in the value of {root} (a {target.Kind} node), {why}"

                    Some root

        let dependencies =
            workflow.Nodes
            |> List.map (fun node ->
                let at = $"nodes.{node.Id}"

                for need in node.Needs do
                    if need = node.Id then
                        problems.Add $"{at}.needs: a node cannot need itself"
                    elif not (ids.Contains need) then
                        problems.Add $"{at}.needs: unknown node {need}"

                let read =
                    expressions node
                    |> List.collect (fun (where, parsed) ->
                        match parsed with
                        | Error e ->
                            problems.Add $"{where}: {e}"
                            []
                        | Ok exprs -> exprs |> List.collect Expr.paths |> List.choose (reference where (Some node.Id)))

                let resumed =
                    match node.Kind with
                    | NodeKind.Agent(agent, _, context) ->
                        if not (catalogs.AgentExists agent) then
                            problems.Add $"{at}.agent: no agent {agent}"

                        match context with
                        | AgentContext.Resume other ->
                            match byId.TryFind other with
                            | Some { Kind = NodeKind.Agent _ } when other <> node.Id -> [ other ]
                            | _ ->
                                problems.Add $"{at}.context: resume names an earlier agent node, not {other}"
                                []
                        | AgentContext.Fresh -> []
                    | NodeKind.Goal goal ->
                        match GoalCodecs.spec.Decode goal with
                        | Error issues -> problems.Add $"{at}.goal: {Issue.render issues}"
                        | Ok spec ->
                            for problem in Goal.validate spec do
                                problems.Add $"{at}.goal: {problem}"

                            if not (catalogs.AgentExists spec.Agent) then
                                problems.Add $"{at}.goal.agent: no agent {spec.Agent}"

                        []
                    | NodeKind.Run _ -> []

                let deps =
                    node.Needs @ read @ resumed
                    |> List.filter (fun d -> ids.Contains d && d <> node.Id)
                    |> List.distinct

                node.Id, deps)
            |> Map.ofList

        match workflow.Result with
        | Some result ->
            for parsed in Expr.templates result do
                match parsed with
                | Error e -> problems.Add $"result: {e}"
                | Ok parts ->
                    for part in parts do
                        match part with
                        | Part.Hole e -> Expr.paths e |> List.iter (reference "result" None >> ignore)
                        | Part.Text _ -> ()
        | None -> ()

        // Waves: a node's wave is one more than its latest dependency's; a cycle leaves nodes unplaced.
        let level = Collections.Generic.Dictionary<string, int>()
        let mutable changed = true

        while changed do
            changed <- false

            for node in workflow.Nodes do
                if not (level.ContainsKey node.Id) then
                    let deps = dependencies[node.Id]

                    if deps |> List.forall level.ContainsKey then
                        level[node.Id] <- (deps |> List.map (fun d -> level[d] + 1) |> List.fold max 0)
                        changed <- true

        let unplaced =
            workflow.Nodes
            |> List.filter (fun n -> not (level.ContainsKey n.Id))
            |> List.map _.Id

        if not unplaced.IsEmpty then
            problems.Add $"""nodes: a cycle among {String.concat ", " unplaced}"""

        if problems.Count > 0 then
            Error(List.ofSeq problems |> List.distinct)
        else
            let waves =
                workflow.Nodes
                |> List.groupBy (fun n -> level[n.Id])
                |> List.sortBy fst
                |> List.map (snd >> List.map _.Id)

            Ok
                {
                    Workflow = workflow
                    Dependencies = dependencies
                    Waves = waves
                }

    /// Parses and checks a workflow's JSON.
    let json (catalogs: Catalogs) (json: Json) : Result<Plan, string list> =
        Ir.parse json |> Result.bind (workflow catalogs)
