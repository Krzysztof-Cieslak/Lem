namespace Lem.Workflows

open System
open Lem.Contracts
open Lem.Goals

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

    /// The JSON Schema type (`string`, `integer`, ...) of the values a schema allows, where it is one.
    let rec private jsonTypeOf (s: Schema) : string option =
        match s.Kind with
        | SchemaKind.Named named -> jsonTypeOf named.Body
        | SchemaKind.String _
        | SchemaKind.Enum _ -> Some "string"
        | SchemaKind.Integer _ -> Some "integer"
        | SchemaKind.Number _ -> Some "number"
        | SchemaKind.Boolean -> Some "boolean"
        | SchemaKind.Array _
        | SchemaKind.Tuple _ -> Some "array"
        | SchemaKind.Object _
        | SchemaKind.Map _
        | SchemaKind.Union _ -> Some "object"
        | SchemaKind.Null -> Some "null"
        | _ -> None

    /// The types a JSON Schema's `type` names (none: any).
    let private declaredTypes (json: Json) : string list =
        match Json.tryField "type" json with
        | Some(Json.String t) -> [ t ]
        | Some(Json.Array items) ->
            items
            |> List.choose (fun item ->
                match item with
                | Json.String t -> Some t
                | _ -> None)
        | _ -> []

    let private anySchema: Schema =
        {
            Kind = SchemaKind.Any
            Description = None
        }

    /// The schema a path leads to, where it is known: `Any` past maps, unions with several cases, and
    /// anything else open. Paths that lead nowhere give `Any` too (`checkPath` reports them).
    let rec schemaAt (s: Schema) (segments: Segment list) : Schema =
        match segments with
        | [] -> s
        | segment :: rest ->
            match s.Kind, segment with
            | SchemaKind.Named named, _ -> schemaAt named.Body segments
            | SchemaKind.Nullable inner, _ -> schemaAt inner segments
            | SchemaKind.Map value, Segment.Field _ -> schemaAt value rest
            | SchemaKind.Object o, Segment.Field name ->
                match o.Fields |> List.tryFind (fun f -> f.Name = name) with
                | Some f -> schemaAt f.Schema rest
                | None -> anySchema
            | SchemaKind.Array a, Segment.Index _ -> schemaAt a.Items rest
            | SchemaKind.Tuple items, Segment.Index i when i < items.Length -> schemaAt items[i] rest
            | _ -> anySchema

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

    /// Every expression of a node's own settings (not its body's), by where it is.
    let private expressions (at: string) (node: Node) : (string * Result<Expr list, string>) list =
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

        [
            match node.Kind with
            | NodeKind.Run command -> holes (at + ".run") [ Expr.template command ]
            | NodeKind.Agent(_, input, _) -> holes (at + ".input") (Expr.templates input)
            | NodeKind.Goal goal -> holes (at + ".goal") (Expr.templates goal)
            | NodeKind.FanOut f -> holes (at + ".fanOut.items") [ Expr.template f.Items ]
            | NodeKind.Loop _ -> ()
            | NodeKind.Sub(_, inputs) -> holes (at + ".sub.inputs") (Expr.templates inputs)
            | NodeKind.Ext(_, settings) -> holes (at + ".settings") (Expr.templates settings)
            | NodeKind.Wait(WaitGate.Approval(question, _)) -> holes (at + ".wait.approval") [ Expr.template question ]
            | NodeKind.Wait(WaitGate.Timer _) -> ()
            | NodeKind.Script s -> holes (at + ".input") (Expr.templates s.Input)
            match node.When with
            | Some w -> at + ".when", Expr.condition w |> Result.map List.singleton
            | None -> ()
        ]

    /// A lone `${{ path }}`: its path.
    let private lonePath (text: string) : (string * Segment list) option =
        match Expr.template text with
        | Ok [ Part.Hole(Expr.Path(root, segments)) ] -> Some(root, segments)
        | _ -> None

    let private withError (node: Node) (value: Schema) : Schema =
        // A node that may fail without failing the workflow gives `{error}` then.
        if node.ContinueOnError then
            let error =
                {
                    Name = "error"
                    Schema = schema text
                    Presence = Presence.Optional
                }

            let rec add (s: Schema) =
                match s.Kind with
                | SchemaKind.Named named -> add named.Body
                | SchemaKind.Object o -> schema (SchemaKind.Object { o with Fields = o.Fields @ [ error ] })
                | _ -> schema SchemaKind.Any

            add value
        else
            value

    /// The value a node gives, as a schema (no problems reported: validation reports them).
    /// An approval gate's value (T306a).
    let private approvalValue: Schema =
        schema (
            SchemaKind.Object
                {
                    Fields =
                        [
                            {
                                Name = "approved"
                                Schema = schema SchemaKind.Boolean
                                Presence = Presence.Required
                            }
                            {
                                Name = "timedOut"
                                Schema = schema SchemaKind.Boolean
                                Presence = Presence.Required
                            }
                            {
                                Name = "reason"
                                Schema = schema (SchemaKind.String Schema.noStringFacets)
                                Presence = Presence.Optional
                            }
                            {
                                Name = "grant"
                                Schema = schema (SchemaKind.String Schema.noStringFacets)
                                Presence = Presence.Optional
                            }
                        ]
                    UnknownFields = UnknownFields.Ignore
                }
        )

    /// A timer gate's value: when it ended (RFC 3339).
    let private timerValue: Schema =
        schema (
            SchemaKind.Object
                {
                    Fields =
                        [
                            {
                                Name = "until"
                                Schema = schema (SchemaKind.String Schema.noStringFacets)
                                Presence = Presence.Required
                            }
                        ]
                    UnknownFields = UnknownFields.Ignore
                }
        )

    let rec private valueOf (catalogs: Catalogs) (node: Node) : Schema =
        let value =
            match node.Kind with
            | NodeKind.Run _ -> runValue
            | NodeKind.Goal _ -> goalValue
            | NodeKind.Agent(agent, _, _) ->
                match node.Output with
                | Some(_, schema) -> JsonSchemaLite.read schema
                | None -> catalogs.AgentOutput agent |> Option.defaultValue anySchema
            | NodeKind.Wait(WaitGate.Approval _) -> approvalValue
            | NodeKind.Wait(WaitGate.Timer _) -> timerValue
            | NodeKind.Ext(kind, _) ->
                catalogs.ExtNode kind
                |> Option.bind _.Output
                |> Option.map JsonSchemaLite.read
                |> Option.defaultValue anySchema
            | NodeKind.FanOut f ->
                schema (
                    SchemaKind.Array
                        {
                            Items = resultOf catalogs f.Body
                            MinItems = None
                            MaxItems = None
                        }
                )
            | NodeKind.Loop l -> resultOf catalogs l.Body
            | NodeKind.Sub _ -> anySchema
            // A script node's value has its declared type (T407c), or any.
            | NodeKind.Script _ ->
                match node.Output with
                | Some(_, schema) -> JsonSchemaLite.read schema
                | None -> anySchema

        withError node value

    /// What a body gives: its only node's value, the schema a lone `${{ node.path }}` result leads to, or
    /// `Any`.
    and private resultOf (catalogs: Catalogs) (body: Body) : Schema =
        match body.Result, body.Nodes with
        | None, [ only ] -> valueOf catalogs only
        | Some(Json.String text), nodes ->
            match lonePath text with
            | Some(root, segments) ->
                match nodes |> List.tryFind (fun n -> n.Id = root) with
                | Some n -> schemaAt (valueOf catalogs n) segments
                | None -> anySchema
            | None -> anySchema
        | _ -> anySchema

    /// What a graph may read besides its own nodes: a name's schema, and whether it is a node of an
    /// enclosing graph (reading one makes the enclosing node depend on it).
    type private Visible = Map<string, Schema * bool>

    let private integerSchema = schema integer

    /// Validates a graph (the workflow, or a body inside a node): its dependencies, waves, and the names
    /// of enclosing graphs' nodes it reads.
    let rec private graph
        (catalogs: Catalogs)
        (inputs: InputSpec list)
        (problems: ResizeArray<string>)
        (at: string)
        (outer: Visible)
        (nodes: Node list)
        (result: Json option)
        : Map<string, string list> * string list list * Set<string> =
        let ids = nodes |> List.map _.Id |> Set.ofList
        let byId = nodes |> List.map (fun n -> n.Id, n) |> Map.ofList
        let outerReads = Collections.Generic.HashSet<string>()

        // A path an expression reads, checked against the type of its root: the local node it makes a
        // dependency of, if any.
        let reference (where: string) (self: string option) (extra: Visible) (root: string, segments: Segment list) =
            let check (s: Schema) =
                match checkPath s segments with
                | Ok() -> ()
                | Error why ->
                    let path = root + (segments |> List.map string |> String.concat "")
                    problems.Add $"{where}: {path}: {why}"

            if root = "inputs" then
                match segments with
                | Segment.Field name :: rest ->
                    match inputs |> List.tryFind (fun i -> i.Name = name) with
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
                match extra.TryFind root, byId.TryFind root, outer.TryFind root with
                | Some(s, _), _, _ ->
                    check s
                    None
                | None, Some target, _ ->
                    match checkPath (valueOf catalogs target) segments with
                    | Ok() -> ()
                    | Error why ->
                        let path = root + (segments |> List.map string |> String.concat "")
                        problems.Add $"{where}: {path}: in the value of {root} (a {target.Kind} node), {why}"

                    Some root
                | None, None, Some(s, isNode) ->
                    check s

                    if isNode then
                        outerReads.Add root |> ignore

                    None
                | None, None, None ->
                    let known =
                        "inputs" :: (nodes |> List.map _.Id)
                        @ (outer |> Map.keys |> List.ofSeq)
                        @ (extra |> Map.keys |> List.ofSeq)
                        |> List.distinct
                        |> String.concat ", "

                    problems.Add $"{where}: unknown name {root} (known: {known})"
                    None

        let readsOf (where: string) (self: string option) (extra: Visible) (parsed: Result<Expr list, string>) =
            match parsed with
            | Error e ->
                problems.Add $"{where}: {e}"
                []
            | Ok exprs -> exprs |> List.collect Expr.paths |> List.choose (reference where self extra)

        // What a body inside a node of this graph may read: this graph's other nodes, what this graph
        // may read, and the body's own names.
        let visibleTo (self: string) (own: (string * Schema) list) : Visible =
            let local =
                nodes
                |> List.filter (fun n -> n.Id <> self)
                |> List.map (fun n -> n.Id, (valueOf catalogs n, true))

            let mutable visible = outer

            for name, value in local do
                visible <- visible.Add(name, value)

            for name, s in own do
                visible <- visible.Add(name, (s, false))

            visible

        // A body's reads of this graph's nodes are the enclosing node's dependencies; its reads of names
        // further out are this graph's.
        let bodyReads (bodyOuter: Set<string>) : string list =
            [
                for name in bodyOuter do
                    if ids.Contains name then
                        name
                    elif outer.ContainsKey name then
                        outerReads.Add name |> ignore
            ]

        let dependencies =
            nodes
            |> List.map (fun node ->
                let nat = $"{at}nodes.{node.Id}"

                for need in node.Needs do
                    if need = node.Id then
                        problems.Add $"{nat}.needs: a node cannot need itself"
                    elif not (ids.Contains need) then
                        problems.Add $"{nat}.needs: unknown node {need}"

                let read =
                    expressions nat node
                    |> List.collect (fun (where, parsed) -> readsOf where (Some node.Id) Map.empty parsed)

                match node.Env with
                | Some name when not (catalogs.EnvExists name) ->
                    problems.Add $"{nat}.env: no environment spec {name} (host or project config's environments)"
                | _ -> ()

                match node.Isolation with
                | Some isolation ->
                    if not (catalogs.CopyProviderExists isolation.Provider) then
                        problems.Add $"{nat}.isolation.provider: no workspace-copy provider {isolation.Provider}"

                    match isolation.Resolver with
                    | Some agent when not (catalogs.AgentExists agent) ->
                        problems.Add $"{nat}.isolation.resolver: no agent {agent}"
                    | _ -> ()
                | None -> ()

                // The schema a path read from here leads to, where it is known: a node's value, an enclosing
                // body's name, or an input.
                let schemaOfPath (root: string) (segments: Segment list) : Schema option =
                    match byId.TryFind root, outer.TryFind root with
                    | Some target, _ when target.Id <> node.Id -> Some(schemaAt (valueOf catalogs target) segments)
                    | None, Some(s, _) -> Some(schemaAt s segments)
                    | _ when root = "inputs" ->
                        match segments with
                        | Segment.Field name :: rest ->
                            inputs
                            |> List.tryFind (fun i -> i.Name = name)
                            |> Option.map (fun i -> schemaAt (inputSchema i.Type) rest)
                        | _ -> None
                    | _ -> None

                let more =
                    match node.Kind with
                    | NodeKind.Wait _ -> []
                    | NodeKind.Script s ->
                        if not (catalogs.ScriptLanguage s.Language) then
                            problems.Add
                                $"{nat}.script.language: no runtime serves {s.Language} script nodes (typescript, or a workflow format's)"

                        // Its input against its declared type: a literal one's value, a whole template's type
                        // (what it reads, where known); other templates are checked when it runs.
                        match s.InputType with
                        | Some inputType ->
                            for p in JsonSchemaLite.check $"{nat}.input" inputType s.Input do
                                problems.Add p

                            match s.Input with
                            | Json.String text ->
                                match lonePath text, declaredTypes inputType with
                                | Some(root, segments), (_ :: _ as declared) ->
                                    match schemaOfPath root segments |> Option.bind jsonTypeOf with
                                    | Some actual when
                                        not (
                                            List.contains actual declared
                                            || (actual = "integer" && List.contains "number" declared)
                                        )
                                        ->
                                        let path = root + (segments |> List.map string |> String.concat "")

                                        problems.Add
                                            $"""{nat}.input: {path} is {actual}, not {String.concat " or " declared}"""
                                    | _ -> ()
                                | _ -> ()
                            | _ -> ()
                        | None -> ()

                        []
                    | NodeKind.Ext(kind, settings) ->
                        match catalogs.ExtNode kind with
                        | None -> problems.Add $"{nat}.node: no extension node kind {kind}"
                        | Some info ->
                            match info.Settings with
                            | Some settingsSchema ->
                                for p in JsonSchemaLite.check $"{nat}.settings" settingsSchema settings do
                                    problems.Add p
                            | None -> ()

                        []
                    | NodeKind.Agent(agent, _, context) ->
                        if not (catalogs.AgentExists agent) then
                            problems.Add $"{nat}.agent: no agent {agent}"

                        match context with
                        | AgentContext.Resume other ->
                            match byId.TryFind other with
                            | Some { Kind = NodeKind.Agent _ } when other <> node.Id -> [ other ]
                            | _ ->
                                problems.Add $"{nat}.context: resume names an earlier agent node, not {other}"
                                []
                        | AgentContext.Fresh -> []
                    | NodeKind.Goal goal ->
                        match GoalCodecs.spec.Decode goal with
                        | Error issues -> problems.Add $"{nat}.goal: {Issue.render issues}"
                        | Ok spec ->
                            for problem in Goal.validate spec do
                                problems.Add $"{nat}.goal: {problem}"

                            if not (catalogs.AgentExists spec.Agent) then
                                problems.Add $"{nat}.goal.agent: no agent {spec.Agent}"

                        []
                    | NodeKind.Run _ -> []
                    | NodeKind.FanOut f ->
                        // The item's type: the list's item type when `items` is a path into a known list.
                        let item =
                            match lonePath f.Items with
                            | Some(root, segments) ->
                                let listSchema = schemaOfPath root segments

                                let rec itemOf (s: Schema) =
                                    match s.Kind with
                                    | SchemaKind.Named named -> itemOf named.Body
                                    | SchemaKind.Nullable inner -> itemOf inner
                                    | SchemaKind.Array a -> a.Items
                                    | SchemaKind.Any
                                    | SchemaKind.AnyOf _
                                    | SchemaKind.Ref _
                                    | SchemaKind.Tuple _ -> anySchema
                                    | _ ->
                                        problems.Add
                                            $"{nat}.fanOut.items: {f.Items.Trim()} is {kindName s}, not a list"

                                        anySchema

                                listSchema |> Option.map itemOf |> Option.defaultValue anySchema
                            | None -> anySchema

                        let visible = visibleTo node.Id [ "item", item; "index", integerSchema ]

                        let _, _, reads =
                            graph catalogs inputs problems $"{nat}.fanOut." visible f.Body.Nodes f.Body.Result

                        match f.Join with
                        | Join.AtLeast n when n > f.MaxItems ->
                            problems.Add
                                $"{nat}.fanOut.join: at least {n} of at most {f.MaxItems} items can never hold"
                        | _ -> ()

                        bodyReads reads
                    | NodeKind.Loop l ->
                        let result = resultOf catalogs l.Body

                        let nullable = schema (SchemaKind.Nullable result)

                        let visible = visibleTo node.Id [ "iteration", integerSchema; "previous", nullable ]

                        let _, _, reads =
                            graph catalogs inputs problems $"{nat}.loop." visible l.Body.Nodes l.Body.Result

                        // `until` sees the iteration's result and its body's nodes too.
                        let untilScope: Visible =
                            let mutable v = visible.Add("result", (result, false))

                            for n in l.Body.Nodes do
                                v <- v.Add(n.Id, (valueOf catalogs n, false))

                            v

                        let untilReads =
                            match Expr.condition l.Until with
                            | Error e ->
                                problems.Add $"{nat}.loop.until: {e}"
                                Set.empty
                            | Ok e ->
                                let _, _, r =
                                    graph
                                        catalogs
                                        inputs
                                        problems
                                        $"{nat}.loop.until."
                                        untilScope
                                        []
                                        (Some(Json.String("${{ " + string e + " }}")))

                                r

                        bodyReads (Set.union reads untilReads)
                    | NodeKind.Sub(workflow, subInputs) ->
                        let workflow =
                            match workflow with
                            | Json.String name ->
                                match catalogs.WorkflowNamed name with
                                | Some named -> named
                                | None ->
                                    problems.Add $"{nat}.sub.workflow: no workflow {name} in the catalog"

                                    Json.Object
                                        [
                                            "name", Json.String name
                                            "nodes", Json.Object [ "none", Json.Object [ "run", Json.String "true" ] ]
                                        ]
                            | given -> given

                        match Ir.parse workflow with
                        | Error es ->
                            for e in es do
                                problems.Add $"{nat}.sub.workflow.{e}"
                        | Ok inner ->
                            let innerProblems = ResizeArray<string>()

                            let _, _, _ =
                                graph
                                    catalogs
                                    inner.Inputs
                                    innerProblems
                                    $"{nat}.sub.workflow."
                                    Map.empty
                                    inner.Nodes
                                    inner.Result

                            for e in innerProblems do
                                problems.Add e

                            match subInputs with
                            | Json.Object fields ->
                                for k, _ in fields do
                                    if not (inner.Inputs |> List.exists (fun i -> i.Name = k)) then
                                        problems.Add $"{nat}.sub.inputs.{k}: the workflow takes no such input"

                                for i in inner.Inputs do
                                    if i.Default.IsNone && not (fields |> List.exists (fun (k, _) -> k = i.Name)) then
                                        problems.Add $"{nat}.sub.inputs.{i.Name}: required"
                            | _ -> problems.Add $"{nat}.sub.inputs: an object of inputs by name"

                        []

                let deps =
                    node.Needs @ read @ more
                    |> List.filter (fun d -> ids.Contains d && d <> node.Id)
                    |> List.distinct

                node.Id, deps)
            |> Map.ofList

        match result with
        | Some r ->
            // A graph's result reads its own nodes (all of which end before it) and what it may see.
            for parsed in Expr.templates r do
                match parsed with
                | Error e -> problems.Add $"{at}result: {e}"
                | Ok parts ->
                    for part in parts do
                        match part with
                        | Part.Hole e -> Expr.paths e |> List.iter (reference $"{at}result" None Map.empty >> ignore)
                        | Part.Text _ -> ()
        | None -> ()

        // Waves: a node's wave is one more than its latest dependency's; a cycle leaves nodes unplaced.
        let level = Collections.Generic.Dictionary<string, int>()
        let mutable changed = true

        while changed do
            changed <- false

            for node in nodes do
                if not (level.ContainsKey node.Id) then
                    let deps = dependencies[node.Id]

                    if deps |> List.forall level.ContainsKey then
                        level[node.Id] <- (deps |> List.map (fun d -> level[d] + 1) |> List.fold max 0)
                        changed <- true

        let unplaced =
            nodes |> List.filter (fun n -> not (level.ContainsKey n.Id)) |> List.map _.Id

        if not unplaced.IsEmpty then
            problems.Add $"""{at}nodes: a cycle among {String.concat ", " unplaced}"""

        let waves =
            nodes
            |> List.filter (fun n -> level.ContainsKey n.Id)
            |> List.groupBy (fun n -> level[n.Id])
            |> List.sortBy fst
            |> List.map (snd >> List.map _.Id)

        dependencies, waves, Set.ofSeq outerReads

    /// A body's plan: its nodes' dependencies and waves (bodies are checked with their workflow).
    let body (body: Body) : Map<string, string list> * string list list =
        let quiet: Catalogs =
            {
                AgentExists = fun _ -> true
                AgentOutput = fun _ -> None
                CopyProviderExists = fun _ -> true
                WorkflowNamed = fun _ -> None
                ExtNode = fun _ -> Some { Settings = None; Output = None }
                ScriptLanguage = fun _ -> true
                EnvExists = fun _ -> true
                OutputKind = fun _ -> Some(Json.Object [])
            }

        let problems = ResizeArray<string>()
        let ids = body.Nodes |> List.map _.Id |> Set.ofList

        // Every root an expression of the body reads that is not one of its nodes is visible from outside.
        let roots =
            body.Nodes
            |> List.collect (fun n ->
                expressions "" n
                |> List.collect (fun (_, parsed) ->
                    match parsed with
                    | Ok exprs -> exprs |> List.collect Expr.paths |> List.map fst
                    | Error _ -> []))
            |> List.filter (fun r -> not (ids.Contains r) && r <> "inputs")

        let visible: Visible =
            // Names from outside are visible to the body; only its own nodes order it.
            roots
            |> List.fold (fun (v: Visible) r -> v.Add(r, (anySchema, false))) Map.empty

        let deps, waves, _ = graph quiet [] problems "" visible body.Nodes None
        deps, waves

    /// Checks a workflow: `Ok` with its plan, or every problem found.
    let workflow (catalogs: Catalogs) (workflow: Workflow) : Result<Plan, string list> =
        let problems = ResizeArray<string>()

        let dependencies, waves, _ =
            graph catalogs workflow.Inputs problems "" Map.empty workflow.Nodes workflow.Result

        // Safe outputs (T405): each kind must be installed.
        for decl in workflow.Outputs do
            if (catalogs.OutputKind decl.Kind).IsNone then
                problems.Add $"outputs.{decl.Kind}: no safe-output kind {decl.Kind} (an extension's `safe-output-kind`)"

        if problems.Count > 0 then
            Error(List.ofSeq problems |> List.distinct)
        else
            Ok
                {
                    Workflow = workflow
                    Dependencies = dependencies
                    Waves = waves
                }

    /// Parses and checks a workflow's JSON.
    let json (catalogs: Catalogs) (json: Json) : Result<Plan, string list> =
        Ir.parse json |> Result.bind (workflow catalogs)
