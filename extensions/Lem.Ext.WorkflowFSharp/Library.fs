// Generated from src/Lem.Workflows.FSharp/Workflows.fs by tests/Lem.Workflows.FSharp.Tests. Do not edit:
// rerun the tests with UPDATE_GOLDEN=1.
/// The F# workflows library's source, which lem writes beside `.fsx` workflows as `lem.fsx`.
module Lem.Ext.WorkflowFSharp.Library

[<Literal>]
let Source =
    """/// Typed F# workflows (spec §8.4, T407): a `workflow "name" { }` computation expression whose `let!` binds
/// typed views of nodes' values (`RunValue`, `GoalValue`, an agent's output, an extension node's), so a
/// reference to another node's value is checked by the F# compiler, and which compiles to the workflow IR
/// (docs/modules/workflows.md). Fields of views are expressions (`Expr<'T>`): used in a later node (in an
/// interpolated string, a setting, a condition) they write `${{ review.verdict }}`, which is also the
/// edge between the nodes. The builder only records nodes and what they read: nodes that do not read each
/// other still run at once.
///
/// Self-contained (FSharp.Core and System only): lem writes this file beside `.fsx` workflows as `lem.fsx`;
/// a script `#load "lem.fsx"`s it, and the bundled `lem.workflow.fsharp` runs scripts with `dotnet fsi`.
// Lists of one key/value pair are lists of pairs here, not mistakes.
#nowarn "3886"

module Lem.Workflows.FSharp

open System
open System.Collections
open System.Text
open Microsoft.FSharp.Reflection

/// JSON as the library writes it (the workflow IR).
[<RequireQualifiedAccess>]
type JsonValue =
    | Null
    | Bool of bool
    | Number of string
    | String of string
    | Array of JsonValue list
    | Object of (string * JsonValue) list

[<RequireQualifiedAccess>]
module JsonValue =
    let private escape (sb: StringBuilder) (s: string) =
        sb.Append '"' |> ignore

        for c in s do
            match c with
            | '"' -> sb.Append "\\\"" |> ignore
            | '\\' -> sb.Append "\\\\" |> ignore
            | '\n' -> sb.Append "\\n" |> ignore
            | '\r' -> sb.Append "\\r" |> ignore
            | '\t' -> sb.Append "\\t" |> ignore
            | c when c < ' ' -> sb.Append("\\u").Append((int c).ToString("x4")) |> ignore
            | c -> sb.Append c |> ignore

        sb.Append '"' |> ignore

    let rec private write (sb: StringBuilder) (value: JsonValue) =
        match value with
        | JsonValue.Null -> sb.Append "null" |> ignore
        | JsonValue.Bool b -> sb.Append(if b then "true" else "false") |> ignore
        | JsonValue.Number n -> sb.Append n |> ignore
        | JsonValue.String s -> escape sb s
        | JsonValue.Array items ->
            sb.Append '[' |> ignore

            items
            |> List.iteri (fun i item ->
                if i > 0 then
                    sb.Append ',' |> ignore

                write sb item)

            sb.Append ']' |> ignore
        | JsonValue.Object fields ->
            sb.Append '{' |> ignore

            fields
            |> List.iteri (fun i (k, v) ->
                if i > 0 then
                    sb.Append ',' |> ignore

                escape sb k
                sb.Append ':' |> ignore
                write sb v)

            sb.Append '}' |> ignore

    /// The JSON text.
    let serialize (value: JsonValue) : string =
        let sb = StringBuilder()
        write sb value
        sb.ToString()

/// An expression of a workflow (`${{ }}`): a path into the inputs or a node's value (`review.verdict`), a
/// literal, or a comparison. Its text is the expression; as a string it is the template `${{ text }}`, so
/// it can be used in an interpolated string.
[<Sealed>]
type Expr<'T>(text: string) =
    /// The expression, e.g. `review.verdict`.
    member _.Text = text

    override _.ToString() = "${{ " + text + " }}"

    override this.Equals(other) =
        match other with
        | :? Expr<'T> as e -> e.Text = this.Text
        | _ -> false

    override _.GetHashCode() = text.GetHashCode()

/// What the library builds views of: a field of a view is named in camelCase in the IR.
[<RequireQualifiedAccess>]
module Naming =
    let camel (name: string) =
        if name = "" then
            name
        else
            string (Char.ToLowerInvariant name[0]) + name.Substring 1

/// Expressions: literals, fields and items, comparisons and logic.
[<RequireQualifiedAccess>]
module Expr =
    /// An expression from its text (an escape hatch: nothing is checked).
    let raw<'T> (text: string) : Expr<'T> = Expr<'T>(text)

    let private quote (s: string) =
        "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'"

    /// A literal: strings, numbers, booleans.
    let lit (value: 'T) : Expr<'T> =
        match box value with
        | :? string as s -> Expr<'T>(quote s)
        | :? bool as b -> Expr<'T>(if b then "true" else "false")
        | null -> Expr<'T>("null")
        | :? IFormattable as f -> Expr<'T>(f.ToString(null, Globalization.CultureInfo.InvariantCulture))
        | other -> Expr<'T>(quote (string other))

    /// A field of an object value, by its name in the IR.
    let field<'T, 'U> (name: string) (e: Expr<'T>) : Expr<'U> = Expr<'U>(e.Text + "." + name)

    /// The item `index` of a list's expression (a step's list value: `Expr.item 0 errors`).
    let item<'T> (index: int) (list: Expr<'T list>) : Expr<'T> = Expr<'T>($"{list.Text}[{index}]")

    let private binary (op: string) (a: Expr<'A>) (b: Expr<'B>) : Expr<bool> = Expr<bool>($"({a.Text} {op} {b.Text})")

    let equals (a: Expr<'T>) (b: Expr<'T>) = binary "==" a b
    let notEquals (a: Expr<'T>) (b: Expr<'T>) = binary "!=" a b
    let less (a: Expr<'T>) (b: Expr<'T>) = binary "<" a b
    let greater (a: Expr<'T>) (b: Expr<'T>) = binary ">" a b
    let lessOrEqual (a: Expr<'T>) (b: Expr<'T>) = binary "<=" a b
    let greaterOrEqual (a: Expr<'T>) (b: Expr<'T>) = binary ">=" a b
    let both (a: Expr<bool>) (b: Expr<bool>) = binary "&&" a b
    let either (a: Expr<bool>) (b: Expr<bool>) = binary "||" a b
    let not (a: Expr<bool>) : Expr<bool> = Expr<bool>($"!({a.Text})")

    /// Whether a value counts as true (`false`, `null`, `0` and `""` do not): any expression as a condition.
    let truthy (a: Expr<'T>) : Expr<bool> = Expr<bool>(a.Text)

/// `a ==. b`, `a <>. b`, `a <. b`, `a >. b`, `a <=. b`, `a >=. b`, `a &&. b`, `a ||. b`.
let (==.) a b = Expr.equals a b
let (<>.) a b = Expr.notEquals a b
let (<.) a b = Expr.less a b
let (>.) a b = Expr.greater a b
let (<=.) a b = Expr.lessOrEqual a b
let (>=.) a b = Expr.greaterOrEqual a b
let (&&.) a b = Expr.both a b
let (||.) a b = Expr.either a b

/// A literal expression.
let lit (value: 'T) : Expr<'T> = Expr.lit value

/// Views: a node's value (or an input, an item) seen as F# values whose fields are expressions.
[<RequireQualifiedAccess>]
module View =
    let private isExpr (t: Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<Expr<obj>>

    /// The view of a value at a path: an `Expr<'T>`, or a record (F# or anonymous) whose fields are views.
    let rec at (t: Type) (path: string) : obj =
        if isExpr t then
            Activator.CreateInstance(t, [| box path |])
        elif FSharpType.IsRecord(t, true) then
            let fields =
                FSharpType.GetRecordFields(t, true)
                |> Array.map (fun f -> at f.PropertyType (path + "." + Naming.camel f.Name))

            FSharpValue.MakeRecord(t, fields, true)
        else
            failwith $"a view is an Expr<_> or a record of views, not {t.Name}"

    let atOf<'V> (path: string) : 'V = at typeof<'V> path :?> 'V

    /// The item `index` of a list's view.
    let item<'V> (index: int) (list: Expr<'V list>) : 'V = atOf<'V> $"{list.Text}[{index}]"

/// A value as JSON: expressions as templates, strings, numbers, booleans, options, lists, maps, records
/// (F# and anonymous, fields in camelCase).
[<RequireQualifiedAccess>]
module Value =
    let rec toJson (value: obj) : JsonValue =
        match value with
        | null -> JsonValue.Null
        | :? JsonValue as j -> j
        | :? string as s -> JsonValue.String s
        | :? bool as b -> JsonValue.Bool b
        | :? int as n -> JsonValue.Number(string n)
        | :? int64 as n -> JsonValue.Number(string n)
        | :? float as n -> JsonValue.Number(n.ToString("R", Globalization.CultureInfo.InvariantCulture))
        | :? decimal as n -> JsonValue.Number(n.ToString(Globalization.CultureInfo.InvariantCulture))
        | _ ->
            let t = value.GetType()

            if t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<Expr<obj>> then
                JsonValue.String(string value)
            elif t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<option<obj>> then
                match FSharpValue.GetUnionFields(value, t) with
                | _, [| inner |] -> toJson inner
                | _ -> JsonValue.Null
            elif FSharpType.IsRecord(t, true) then
                JsonValue.Object(
                    FSharpType.GetRecordFields(t, true)
                    |> Array.map (fun f -> Naming.camel f.Name, toJson (f.GetValue value))
                    |> List.ofArray
                )
            else
                match value with
                | :? IEnumerable as items ->
                    let all = items |> Seq.cast<obj> |> List.ofSeq

                    let isPair (o: obj) =
                        o <> null
                        && o.GetType().IsGenericType
                        && o.GetType().GetGenericTypeDefinition() =
                            typedefof<Collections.Generic.KeyValuePair<obj, obj>>

                    if not all.IsEmpty && all |> List.forall isPair then
                        JsonValue.Object(
                            all
                            |> List.map (fun pair ->
                                let pt = pair.GetType()

                                string (pt.GetProperty("Key").GetValue pair),
                                toJson (pt.GetProperty("Value").GetValue pair))
                        )
                    else
                        JsonValue.Array(all |> List.map toJson)
                | _ -> JsonValue.String(string value)

/// An input's default value (`[<Default "main">]` on a field of the inputs' record).
[<AttributeUsage(AttributeTargets.Property ||| AttributeTargets.Field)>]
type DefaultAttribute(value: obj) =
    inherit Attribute()
    member _.Value = value

/// What an input or a node is for, for people (`[<Doc "…">]`).
[<AttributeUsage(AttributeTargets.Property ||| AttributeTargets.Field)>]
type DocAttribute(text: string) =
    inherit Attribute()
    member _.Text = text

/// A node of a workflow: its id and its members in the IR.
type Node =
    {
        Id: string
        Members: (string * JsonValue) list
    }

/// A node and the typed view of its value.
type Step<'V> = { Node: Node; View: 'V }

/// What a workflow or a body has recorded.
type State =
    {
        Nodes: Node list
        Result: JsonValue option
        Settings: (string * JsonValue) list
        Inputs: (string * JsonValue) list
    }

/// The nodes of a body (a fan-out's item, a loop's iteration) and its result's view.
type Steps<'R> = { State: State }

/// A setting of the workflow (`do! description "…"`).
type Setting = { Name: string; Value: JsonValue }

/// The workflow's inputs and their typed view.
type Inputs<'V> =
    {
        Declared: (string * JsonValue) list
        View: 'V
    }

/// A workflow: its name and its IR.
type Workflow =
    {
        Name: string
        Ir: JsonValue
    }

    /// Its IR as JSON text.
    member this.Json = JsonValue.serialize this.Ir

    override this.ToString() = "workflow " + this.Name

[<RequireQualifiedAccess>]
module State =
    let empty: State =
        {
            Nodes = []
            Result = None
            Settings = []
            Inputs = []
        }

    let private nodesJson (nodes: Node list) =
        JsonValue.Object(nodes |> List.map (fun n -> n.Id, JsonValue.Object n.Members))

    /// A body's members: its nodes and its result.
    let body (state: State) : (string * JsonValue) list =
        [
            "nodes", nodesJson state.Nodes
            match state.Result with
            | Some r -> "result", r
            | None -> ()
        ]

    /// A workflow's IR.
    let ir (name: string) (state: State) : JsonValue =
        JsonValue.Object(
            [ "name", JsonValue.String name ]
            @ state.Settings
            @ (if state.Inputs.IsEmpty then
                   []
               else
                   [ "inputs", JsonValue.Object state.Inputs ])
            @ body state
        )

    let private setting (s: Setting) (state: State) : State =
        { state with
            Settings =
                (state.Settings |> List.filter (fun (k, _) -> k <> s.Name))
                @ [ s.Name, s.Value ]
        }

    let addNode (node: Node) (state: State) =
        if state.Nodes |> List.exists (fun n -> n.Id = node.Id) then
            failwith $"two nodes have the id {node.Id}"

        { state with
            Nodes = node :: state.Nodes
        }

    let addSetting = setting

    let result (value: obj) : State =
        match value with
        | :? unit
        | null -> empty
        | v ->
            { empty with
                Result = Some(Value.toJson v)
            }

/// The workflows a script defines, in order; printed for lem when it runs the script (`LEM_WORKFLOWS_EXPORT`).
[<RequireQualifiedAccess>]
module Registry =
    let all = Collections.Generic.List<Workflow>()

    /// The line lem reads: `LEM-WORKFLOW <IR>`.
    [<Literal>]
    let Marker = "LEM-WORKFLOW "

    let add (workflow: Workflow) =
        all.Add workflow

        if Environment.GetEnvironmentVariable "LEM_WORKFLOWS_EXPORT" = "1" then
            Console.Out.WriteLine(Marker + workflow.Json)
            Console.Out.Flush()

/// What a builder has recorded, with the type of its result's view (`'R`).
type Built<'R> = { State: State }

/// The builder of a workflow's or a body's nodes.
type StepsBuilderBase() =
    member _.Bind(step: Step<'V>, f: 'V -> Built<'R>) : Built<'R> =
        {
            State = State.addNode step.Node (f step.View).State
        }

    member _.Bind(setting: Setting, f: unit -> Built<'R>) : Built<'R> =
        {
            State = State.addSetting setting (f ()).State
        }

    member _.Bind(inputs: Inputs<'V>, f: 'V -> Built<'R>) : Built<'R> =
        {
            State =
                { (f inputs.View).State with
                    Inputs = inputs.Declared
                }
        }

    member _.Return(value: 'R) : Built<'R> = { State = State.result (box value) }
    member _.Zero() : Built<'R> = { State = State.empty }
    member _.Delay(f: unit -> Built<'R>) = f

    member _.Combine(a: Built<unit>, b: unit -> Built<'R>) : Built<'R> =
        let rest = (b ()).State

        {
            State =
                { rest with
                    Nodes = a.State.Nodes @ rest.Nodes
                    Settings = a.State.Settings @ rest.Settings
                }
        }

/// `workflow "name" { … }`.
type WorkflowBuilder(name: string) =
    inherit StepsBuilderBase()

    member _.Run(f: unit -> Built<'R>) : Workflow =
        let workflow =
            {
                Name = name
                Ir = State.ir name (f ()).State
            }

        Registry.add workflow
        workflow

/// `steps { … }`: a body's nodes and result.
type StepsBuilder() =
    inherit StepsBuilderBase()
    member _.Run(f: unit -> Built<'R>) : Steps<'R> = { State = (f ()).State }

/// A workflow: `workflow "fix-ci" { let! logs = run "logs" "…"; …; return {| … |} }`.
let workflow (name: string) = WorkflowBuilder name

/// The nodes of a fan-out's item or a loop's iteration.
let steps = StepsBuilder()

// ---- settings ----

let description (text: string) : Setting =
    {
        Name = "description"
        Value = JsonValue.String text
    }

let instructions (text: string) : Setting =
    {
        Name = "instructions"
        Value = JsonValue.String text
    }

/// Offered as a command of its own (`/<name>`).
let command: Setting =
    {
        Name = "command"
        Value = JsonValue.Bool true
    }

/// The safe outputs its agents may ask for (T405), by kind: `true`, or `{| max = 3; approval = true |}`
/// (`max`, `target`, `staged`, `approval`).
let outputs (declared: (string * obj) list) : Setting =
    {
        Name = "outputs"
        Value = JsonValue.Object(declared |> List.map (fun (kind, settings) -> kind, Value.toJson settings))
    }

/// What the workflow may spend (dollars).
let budget (usd: decimal) : Setting =
    {
        Name = "budget"
        Value = JsonValue.Object [ "usd", Value.toJson (box usd) ]
    }

// ---- inputs ----

let private typeOfInput (t: Type) : string =
    let t =
        if t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<Expr<obj>> then
            t.GetGenericArguments()[0]
        else
            t

    if t = typeof<string> then
        "string"
    elif t = typeof<int> || t = typeof<int64> then
        "integer"
    elif t = typeof<float> || t = typeof<decimal> then
        "number"
    elif t = typeof<bool> then
        "boolean"
    elif
        t.IsArray
        || (t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<list<obj>>)
    then
        "array"
    elif FSharpType.IsRecord(t, true) then
        "object"
    else
        "any"

/// The workflow's inputs, from a record whose fields are `Expr<_>` (their types are the inputs' types;
/// `[<Default x>]` gives a default, `[<Doc "…">]` a description).
let inputs<'V> () : Inputs<'V> =
    let t = typeof<'V>

    if not (FSharpType.IsRecord(t, true)) then
        failwith "inputs<'V>: 'V is a record whose fields are Expr<_>"

    let declared =
        FSharpType.GetRecordFields(t, true)
        |> Array.map (fun f ->
            let name = Naming.camel f.Name

            let defaultValue =
                f.GetCustomAttributes(typeof<DefaultAttribute>, true)
                |> Array.tryHead
                |> Option.map (fun a -> Value.toJson (a :?> DefaultAttribute).Value)

            let doc =
                f.GetCustomAttributes(typeof<DocAttribute>, true)
                |> Array.tryHead
                |> Option.map (fun a -> (a :?> DocAttribute).Text)

            name,
            JsonValue.Object(
                [ "type", JsonValue.String(typeOfInput f.PropertyType) ]
                @ (doc
                   |> Option.map (fun d -> [ "description", JsonValue.String d ])
                   |> Option.defaultValue [])
                @ (defaultValue |> Option.map (fun d -> [ "default", d ]) |> Option.defaultValue [])
            ))
        |> List.ofArray

    {
        Declared = declared
        View = View.atOf<'V> "inputs"
    }

// ---- built-in views ----

/// The value of a `run` node.
type RunValue =
    {
        ExitCode: Expr<int>
        Stdout: Expr<string>
        Stderr: Expr<string>
        /// Standard output and error together (tails).
        Output: Expr<string>
    }

/// The value of a `goal` node.
type GoalValue =
    {
        Checkpoint: Expr<string>
        /// What the goal changed, as a patch.
        Diff: Expr<string>
        Iterations: Expr<int>
    }

/// `TaskResult` (the implementer's output).
type TaskResult =
    {
        Summary: Expr<string>
        Changes: Expr<Expr<string> list>
    }

/// A finding of a review.
type Finding =
    {
        File: Expr<string>
        Message: Expr<string>
    }

/// `Review` (the reviewer's output).
type Review =
    {
        Verdict: Expr<string>
        Summary: Expr<string>
        Findings: Expr<Finding list>
    }

/// A step of a plan.
type PlanStep =
    {
        Title: Expr<string>
        Detail: Expr<string>
    }

/// `Plan` (the planner's output).
type Plan =
    {
        Summary: Expr<string>
        Steps: Expr<PlanStep list>
    }

/// A value whose shape is not known: fields by name (`Expr.field`).
type AnyValue = { Value: Expr<obj> }

// ---- nodes ----

let private nodeOf<'V> (id: string) (members: (string * JsonValue) list) : Step<'V> =
    let view =
        if typeof<'V> = typeof<AnyValue> then
            box { Value = Expr<obj>(id) } :?> 'V
        else
            View.atOf<'V> id

    {
        Node = { Id = id; Members = members }
        View = view
    }

/// A command line run in the workspace (an interpolated string: `$"echo {logs.Stdout}"`).
let run (id: string) (command: string) : Step<RunValue> =
    nodeOf id [ "run", JsonValue.String command ]

/// The JSON Schema of a view type (a record of `Expr<_>`, lists of them): its fields in camelCase, each
/// required.
let rec private schemaOfView (t: Type) : JsonValue =
    let isExpr (t: Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<Expr<obj>>

    let isList (t: Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<list<obj>>

    let ofValue (t: Type) : JsonValue =
        if t = typeof<string> then
            JsonValue.Object [ "type", JsonValue.String "string" ]
        elif t = typeof<int> || t = typeof<int64> then
            JsonValue.Object [ "type", JsonValue.String "integer" ]
        elif t = typeof<float> || t = typeof<decimal> then
            JsonValue.Object [ "type", JsonValue.String "number" ]
        elif t = typeof<bool> then
            JsonValue.Object [ "type", JsonValue.String "boolean" ]
        elif isList t then
            JsonValue.Object
                [
                    "type", JsonValue.String "array"
                    "items", schemaOfView (t.GetGenericArguments()[0])
                ]
        elif t.IsArray then
            JsonValue.Object [ "type", JsonValue.String "array"; "items", schemaOfView (t.GetElementType()) ]
        elif t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<option<obj>> then
            // null or the value: no constraint beyond the value's own.
            JsonValue.Object []
        elif FSharpType.IsRecord(t, true) then
            schemaOfView t
        else
            JsonValue.Object []

    if isExpr t then
        ofValue (t.GetGenericArguments()[0])
    elif FSharpType.IsRecord(t, true) then
        let fields = FSharpType.GetRecordFields(t, true)

        JsonValue.Object
            [
                "type", JsonValue.String "object"
                "properties",
                JsonValue.Object(
                    fields
                    |> Array.map (fun f -> Naming.camel f.Name, schemaOfView f.PropertyType)
                    |> List.ofArray
                )
                "required",
                JsonValue.Array(
                    fields
                    |> Array.map (fun f -> JsonValue.String(Naming.camel f.Name))
                    |> List.ofArray
                )
            ]
    else
        ofValue t

/// Views of the agents' own output types: agents answer with them already.
let private ownOutputs: Type list =
    [
        typeof<TaskResult>
        typeof<Review>
        typeof<Plan>
        typeof<AnyValue>
        typeof<RunValue>
        typeof<GoalValue>
    ]

/// An agent invoked with an input (a string is a task; a record or anonymous record its typed input); its
/// value is seen as `'Out`: the agent's own type (`TaskResult`, `Review`, `Plan`), or your record of
/// `Expr<_>`, which the agent is then asked for (its JSON Schema is the node's `output`, T304e).
let agent<'Out> (id: string) (agentName: string) (input: obj) : Step<'Out> =
    let output =
        if
            List.contains typeof<'Out> ownOutputs
            || not (FSharpType.IsRecord(typeof<'Out>, true))
        then
            []
        else
            [
                "output",
                JsonValue.Object(
                    [ "title", JsonValue.String typeof<'Out>.Name ]
                    @ (match schemaOfView typeof<'Out> with
                       | JsonValue.Object fields -> fields
                       | _ -> [])
                )
            ]

    nodeOf id ([ "agent", JsonValue.String agentName; "input", Value.toJson input ] @ output)


/// A check of a goal.
type Check = JsonValue

[<RequireQualifiedAccess>]
module Check =
    /// A command that must exit 0.
    let command (name: string) (commandLine: string) : Check =
        JsonValue.Object
            [
                "kind", JsonValue.String "command"
                "name", JsonValue.String name
                "run", JsonValue.String commandLine
            ]

    /// A check from its JSON (docs/modules/goals.md).
    let ofValue (value: obj) : Check = Value.toJson value

/// A goal: an objective and its checks, run until they pass (docs/modules/goals.md).
let goal (id: string) (objective: string) (checks: Check list) : Step<GoalValue> =
    nodeOf
        id
        [
            "goal", JsonValue.Object [ "objective", JsonValue.String objective; "verify", JsonValue.Array checks ]
        ]

/// The value of an approval gate (T306a).
type ApprovalValue =
    {
        Approved: Expr<bool>
        TimedOut: Expr<bool>
        Reason: Expr<string>
    }

/// The value of a timer gate: when it ended (RFC 3339).
type TimerValue = { Until: Expr<string> }

/// Waits for a person's approval (a question, templates allowed), at most `timeout` seconds (T306a).
let approval (id: string) (question: string) (timeout: int option) : Step<ApprovalValue> =
    nodeOf
        id
        [
            "wait",
            JsonValue.Object(
                [ "approval", JsonValue.String question ]
                @ (timeout
                   |> Option.map (fun t -> [ "timeout", JsonValue.Number(string t) ])
                   |> Option.defaultValue [])
            )
        ]

/// Waits this many seconds (T306a).
let timer (id: string) (seconds: int) : Step<TimerValue> =
    nodeOf id [ "wait", JsonValue.Object [ "seconds", JsonValue.Number(string seconds) ] ]

/// Waits until an instant (RFC 3339) (T306a).
let timerUntil (id: string) (until: string) : Step<TimerValue> =
    nodeOf id [ "wait", JsonValue.Object [ "until", JsonValue.String until ] ]

/// A node kind an extension contributes (`workflow-node`), with its settings; its value seen as `'Out`.
let node<'Out> (id: string) (kind: string) (settings: obj) : Step<'Out> =
    nodeOf id [ "node", JsonValue.String kind; "settings", Value.toJson settings ]

/// A workflow of the catalog, by name, with its inputs; its result seen as `'Out`.
let sub<'Out> (id: string) (workflowName: string) (inputs: obj) : Step<'Out> =
    nodeOf
        id
        [
            "sub", JsonValue.Object [ "workflow", JsonValue.String workflowName; "inputs", Value.toJson inputs ]
        ]

// ---- F# functions as nodes (T407d) ----

/// Values of step functions from and to JSON: strings, numbers, booleans, options (`null` is `None`),
/// lists, arrays, records (F# and anonymous, fields in camelCase), `JsonValue` as it is, `unit`.
[<RequireQualifiedAccess>]
module Data =
    type private Lists =
        static member Of<'T>(items: obj list) : 'T list = items |> List.map unbox<'T>

    /// JSON text as a `JsonValue`.
    let parse (text: string) : JsonValue =
        let rec ofElement (e: Text.Json.JsonElement) : JsonValue =
            match e.ValueKind with
            | Text.Json.JsonValueKind.Object ->
                JsonValue.Object(
                    e.EnumerateObject()
                    |> Seq.map (fun p -> p.Name, ofElement p.Value)
                    |> List.ofSeq
                )
            | Text.Json.JsonValueKind.Array -> JsonValue.Array(e.EnumerateArray() |> Seq.map ofElement |> List.ofSeq)
            | Text.Json.JsonValueKind.String -> JsonValue.String(e.GetString())
            | Text.Json.JsonValueKind.Number -> JsonValue.Number(e.GetRawText())
            | Text.Json.JsonValueKind.True -> JsonValue.Bool true
            | Text.Json.JsonValueKind.False -> JsonValue.Bool false
            | _ -> JsonValue.Null

        use document = Text.Json.JsonDocument.Parse text
        ofElement document.RootElement

    let private invariant = Globalization.CultureInfo.InvariantCulture

    let private isOption (t: Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<option<obj>>

    let private isList (t: Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<list<obj>>

    /// A value of type `t` from JSON; fails naming the path (`input.files[2]`) and what was expected.
    let rec ofJson (t: Type) (path: string) (json: JsonValue) : obj =
        let expected (what: string) =
            failwith $"{path}: {what} expected, not {JsonValue.serialize json}"

        let number (parse: string -> obj) (what: string) =
            match json with
            | JsonValue.Number n ->
                try
                    parse n
                with _ ->
                    expected what
            | _ -> expected what

        if t = typeof<JsonValue> then
            box json
        elif t = typeof<unit> then
            null
        elif t = typeof<string> then
            match json with
            | JsonValue.String s -> box s
            | _ -> expected "a string"
        elif t = typeof<bool> then
            match json with
            | JsonValue.Bool b -> box b
            | _ -> expected "a boolean"
        elif t = typeof<int> then
            number (fun n -> box (Int32.Parse(n, invariant))) "an integer"
        elif t = typeof<int64> then
            number (fun n -> box (Int64.Parse(n, invariant))) "an integer"
        elif t = typeof<float> then
            number (fun n -> box (Double.Parse(n, Globalization.NumberStyles.Float, invariant))) "a number"
        elif t = typeof<decimal> then
            number (fun n -> box (Decimal.Parse(n, Globalization.NumberStyles.Float, invariant))) "a number"
        elif isOption t then
            match json with
            | JsonValue.Null -> null
            | _ ->
                let some = FSharpType.GetUnionCases(t) |> Array.find (fun c -> c.Name = "Some")
                FSharpValue.MakeUnion(some, [| ofJson (t.GetGenericArguments()[0]) path json |])
        elif isList t then
            match json with
            | JsonValue.Array items ->
                let item = t.GetGenericArguments()[0]
                let values = items |> List.mapi (fun i j -> ofJson item $"{path}[{i}]" j)

                typeof<Lists>
                    .GetMethod(
                        "Of",
                        Reflection.BindingFlags.Static
                        ||| Reflection.BindingFlags.NonPublic
                        ||| Reflection.BindingFlags.Public
                    )
                    .MakeGenericMethod(item)
                    .Invoke(null, [| box values |])
            | _ -> expected "an array"
        elif t.IsArray then
            match json with
            | JsonValue.Array items ->
                let item = t.GetElementType()
                let array = Array.CreateInstance(item, items.Length)
                items |> List.iteri (fun i j -> array.SetValue(ofJson item $"{path}[{i}]" j, i))
                box array
            | _ -> expected "an array"
        elif FSharpType.IsRecord(t, true) then
            match json with
            | JsonValue.Object members ->
                let values =
                    FSharpType.GetRecordFields(t, true)
                    |> Array.map (fun f ->
                        let name = Naming.camel f.Name

                        match members |> List.tryFind (fun (k, _) -> k = name || k = f.Name) with
                        | Some(_, value) -> ofJson f.PropertyType $"{path}.{name}" value
                        | None when isOption f.PropertyType -> null
                        | None -> failwith $"{path}.{name}: missing")

                FSharpValue.MakeRecord(t, values, true)
            | _ -> expected "an object"
        elif t = typeof<obj> then
            box json
        else
            failwith
                $"{path}: a step function's values are strings, numbers, booleans, options, lists, arrays, records or JsonValue, not {t.Name}"

/// The F# functions of a script's steps, by id: registered as workflows are defined, called when lem runs
/// the script as a step runtime (`Serve`).
[<RequireQualifiedAccess>]
module StepFunctions =
    let private functions =
        Collections.Generic.List<string * (JsonValue -> JsonValue)>()

    /// Registers a step's function.
    let register (id: string) (f: JsonValue -> JsonValue) =
        lock functions (fun () -> functions.Add((id, f)))

    /// Calls a step's function with its input: its value, or why not.
    let call (id: string) (input: JsonValue) : Result<JsonValue, string> =
        let named =
            lock functions (fun () -> functions |> Seq.filter (fun (k, _) -> k = id) |> List.ofSeq)

        match named with
        | [] -> Error $"the script defines no step {id}"
        | [ _, f ] ->
            try
                Ok(f input)
            with e ->
                let e =
                    match e with
                    | :? Reflection.TargetInvocationException as t when not (isNull t.InnerException) ->
                        t.InnerException
                    | e -> e

                Error $"step {id} failed: {e.GetType().Name}: {e.Message}"
        | _ -> Error $"the script defines {named.Length} steps with the id {id}: give them ids of their own"

/// An F# function as a node (T407d): `step "parse" logs.Stdout (fun (text: string) -> ...)`. Its input is
/// a value as an agent's is (expressions of other nodes' values, literals, records of them), given to the
/// function as `'In` once filled in; its value is the function's result, seen as `Expr<'Out>`
/// (`Expr.field "name"` reaches a field). It compiles to a `script` node in `fsharp`: lem runs the script
/// once per run (its process kept for the run) and calls the function per node over JSON lines; each
/// value is journaled, so a replay calls nothing, and an edited script fails the run's next new step.
let step<'In, 'Out> (id: string) (input: obj) (f: 'In -> 'Out) : Step<Expr<'Out>> =
    StepFunctions.register id (fun json -> Value.toJson (box (f (Data.ofJson typeof<'In> "input" json :?> 'In))))

    let output =
        JsonValue.Object(
            [ "title", JsonValue.String typeof<'Out>.Name ]
            @ (match schemaOfView typeof<'Out> with
               | JsonValue.Object fields -> fields
               | _ -> [])
        )

    nodeOf
        id
        [
            "script",
            JsonValue.Object
                [
                    "language", JsonValue.String "fsharp"
                    "code", JsonValue.String id
                    "input", schemaOfView typeof<'In>
                ]
            "input", Value.toJson input
            "output", output
        ]

/// The step runtime's side in the script's process (T407d): lem loads the script with `dotnet fsi --load:`
/// and gives `Serve.run ();;` as its first input; it reads one request per line on standard input
/// (`{"id", "node", "input"}`) and answers each on standard output, after `LEM-STEP `, with
/// `{"id", "value"}` or `{"id", "error"}`. What the functions print goes to standard error.
[<RequireQualifiedAccess>]
module Serve =
    /// The line that says the script is loaded.
    [<Literal>]
    let Ready = "LEM-READY"

    /// The prefix of an answer.
    [<Literal>]
    let Marker = "LEM-STEP "

    /// The answer (JSON text) to a request (JSON text).
    let handle (request: string) : string =
        let reply (id: JsonValue) (key: string) (value: JsonValue) =
            JsonValue.serialize (JsonValue.Object [ "id", id; key, value ])

        match
            (try
                Ok(Data.parse request)
             with e ->
                 Error e.Message)
        with
        | Error e -> reply JsonValue.Null "error" (JsonValue.String $"a request that is not JSON: {e}")
        | Ok(JsonValue.Object members as json) ->
            let field name =
                members |> List.tryPick (fun (k, v) -> if k = name then Some v else None)

            let id = field "id" |> Option.defaultValue JsonValue.Null

            match field "node" with
            | Some(JsonValue.String node) ->
                match StepFunctions.call node (field "input" |> Option.defaultValue JsonValue.Null) with
                | Ok value -> reply id "value" value
                | Error e -> reply id "error" (JsonValue.String e)
            | _ -> reply id "error" (JsonValue.String $"a request names no node: {JsonValue.serialize json}")
        | Ok other ->
            reply JsonValue.Null "error" (JsonValue.String $"a request is an object: {JsonValue.serialize other}")

    /// Serves requests until standard input ends.
    let run () =
        let out = Console.Out
        Console.SetOut Console.Error
        out.WriteLine Ready
        out.Flush()
        let mutable line = Console.In.ReadLine()

        while not (isNull line) do
            if line.Trim() <> "" then
                out.WriteLine(Marker + handle line)
                out.Flush()

            line <- Console.In.ReadLine()

/// A body run once per item of a list (`item` and `index` are its parameters); its value is the list of
/// the bodies' results.
let fanOut<'Item, 'R>
    (id: string)
    (items: Expr<'Item list>)
    (body: 'Item -> Expr<int> -> Steps<'R>)
    : Step<Expr<'R list>> =
    let inner = body (View.atOf<'Item> "item") (Expr<int>("index"))

    nodeOf
        id
        [
            "fanOut", JsonValue.Object([ "items", JsonValue.String(string items) ] @ State.body inner.State)
        ]

/// A body run until `until` holds of its result, at most `max` times (`iteration` and `previous`, the
/// last iteration's result, are its parameters); its value is the last result.
let loop<'R> (id: string) (max: int) (body: Expr<int> -> 'R -> Steps<'R>) (until: 'R -> Expr<bool>) : Step<'R> =
    let inner = body (Expr<int>("iteration")) (View.atOf<'R> "previous")
    let condition = until (View.atOf<'R> "result")

    nodeOf
        id
        [
            "loop",
            JsonValue.Object(
                [
                    "until", JsonValue.String condition.Text
                    "max", JsonValue.Number(string max)
                ]
                @ State.body inner.State
            )
        ]

// ---- modifiers ----

let private withMember (name: string) (value: JsonValue) (s: Step<'V>) : Step<'V> =
    { s with
        Node =
            { s.Node with
                Members = (s.Node.Members |> List.filter (fun (k, _) -> k <> name)) @ [ name, value ]
            }
    }

let private memberOf (name: string) (s: Step<'V>) =
    s.Node.Members |> List.tryFind (fun (k, _) -> k = name) |> Option.map snd

/// Its title, for people.
let titled (title: string) (s: Step<'V>) =
    withMember "title" (JsonValue.String title) s

/// Nodes that must end first, besides those its expressions read.
let needs (ids: string list) (s: Step<'V>) =
    withMember "needs" (JsonValue.Array(ids |> List.map JsonValue.String)) s

/// It runs only when the condition holds.
let whenever (condition: Expr<bool>) (s: Step<'V>) =
    withMember "when" (JsonValue.String condition.Text) s

/// How many more times it runs after failing.
let retry (times: int) (s: Step<'V>) =
    withMember "retry" (JsonValue.Number(string times)) s

/// Its failure does not fail the workflow: its value is then `{error}`.
let continueOnError (s: Step<'V>) =
    withMember "continueOnError" (JsonValue.Bool true) s

/// What it may spend (dollars).
let costing (usd: decimal) (s: Step<'V>) =
    withMember "budget" (JsonValue.Object [ "usd", Value.toJson (box usd) ]) s

/// It works in an environment of config, by name (a container, another machine, a sandbox: T304f).
let inEnvironment (name: string) (s: Step<'V>) =
    withMember "env" (JsonValue.String name) s

/// Its work happens in its own copy of the workspace (`"worktree"`, `"lane"`, an extension's).
let isolated (provider: string) (s: Step<'V>) =
    withMember "isolation" (JsonValue.String provider) s

/// Isolation with settings, a resolver agent for conflicts, and whether changes come back.
let isolatedWith (provider: string) (settings: obj) (resolver: string option) (merge: bool) (s: Step<'V>) =
    withMember
        "isolation"
        (JsonValue.Object(
            [
                "provider", JsonValue.String provider
                "settings", Value.toJson settings
                "merge", JsonValue.String(if merge then "apply" else "none")
            ]
            @ (resolver
               |> Option.map (fun r -> [ "resolver", JsonValue.String r ])
               |> Option.defaultValue [])
        ))
        s

/// A goal's protected paths (globs its worker may not change).
let protect (globs: string list) (s: Step<GoalValue>) : Step<GoalValue> =
    match memberOf "goal" s with
    | Some(JsonValue.Object fields) ->
        withMember
            "goal"
            (JsonValue.Object(
                (fields |> List.filter (fun (k, _) -> k <> "protect"))
                @ [ "protect", JsonValue.Array(globs |> List.map JsonValue.String) ]
            ))
            s
    | _ -> s

/// An agent's session continues another agent node's (`context: {resume}`).
let resuming (otherNode: string) (s: Step<'V>) =
    withMember "context" (JsonValue.Object [ "resume", JsonValue.String otherNode ]) s

/// A step whose value is not used (`do! discard (run …)`).
let discard (s: Step<'V>) : Step<unit> = { Node = s.Node; View = () }
"""
