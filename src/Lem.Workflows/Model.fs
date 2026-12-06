namespace Lem.Workflows

open Lem.Contracts
open Lem.Runs

/// The type of a workflow input.
[<RequireQualifiedAccess>]
type InputType =
    | String
    | Number
    | Integer
    | Boolean
    | Object
    | Array
    | Any

    override this.ToString() =
        match this with
        | String -> "string"
        | Number -> "number"
        | Integer -> "integer"
        | Boolean -> "boolean"
        | Object -> "object"
        | Array -> "array"
        | Any -> "any"

/// An input a workflow takes.
type InputSpec =
    {
        Name: string
        Type: InputType
        Description: string option
        /// Its value when none is given; an input without one is required.
        Default: Json option
    }

    override this.ToString() = $"{this.Name}: {this.Type}"

/// The session an agent node works in.
[<RequireQualifiedAccess>]
type AgentContext =
    /// A fresh session (the default).
    | Fresh
    /// The session of an earlier agent node, prompted again.
    | Resume of node: string

    override this.ToString() =
        match this with
        | Fresh -> "fresh"
        | Resume node -> "resume " + node

/// A node's isolation (T304d): its work happens in its own git worktree, its changes come back as a
/// patch.
type Isolation =
    {
        /// The workspace-copy provider: `worktree` (built in), or an extension's (`<extension>/<id>` or
        /// `<id>`).
        Provider: string
        /// The provider's settings, as the workflow gives them.
        Settings: Json
        /// The agent that integrates changes that do not merge; `None`: a conflict fails the node.
        Resolver: string option
        /// Whether the copy's changes are merged back (`apply`, the default) or left in the copy (`none`).
        Merge: bool
    }

    override this.ToString() = "isolation: " + this.Provider

/// How a fan-out's items decide its end.
[<RequireQualifiedAccess>]
type Join =
    /// Every item must succeed.
    | All
    /// At least one must.
    | Any
    /// At least this many must.
    | AtLeast of int

    override this.ToString() =
        match this with
        | All -> "all"
        | Any -> "any"
        | AtLeast n -> $"at least {n}"

/// The script that defines a script node's function, in a language other than TypeScript (T407da): its
/// path and the SHA-256 of its text.
type ScriptSource =
    {
        Path: string
        Digest: string
    }

    override this.ToString() = $"{this.Path} ({this.Digest})"

/// A script node (T407c): code run as a node, its value its result. TypeScript runs in the deterministic
/// worker; other languages (T407da) in a runtime a workflow format contributes, kept per run.
type ScriptNode =
    {
        /// `typescript`, or a language a workflow format's runtime serves (`fsharp`).
        Language: string
        /// TypeScript: the body of an async function of `input`. Other languages: the name of the function
        /// (the step id) `Source` defines.
        Code: string
        /// The script that defines the function (languages other than TypeScript).
        Source: ScriptSource option
        /// The JSON Schema its input must match.
        InputType: Json option
        /// Its input (templates in its strings).
        Input: Json
    }

    override this.ToString() = "script " + this.Language

/// What a node does.
[<RequireQualifiedAccess>]
type NodeKind =
    /// A command line run in the workspace (a template).
    | Run of command: string
    /// An agent invoked with an input (templates in its strings).
    | Agent of agent: string * input: Json * context: AgentContext
    /// A goal (its JSON, templates in its strings) run as a child run of kind `goal`.
    | Goal of spec: Json
    /// A body run once per item of a list computed at run time (T304b).
    | FanOut of FanOut
    /// A body run until a condition holds (T304b).
    | Loop of Loop
    /// A workflow run as a child run (T304b): its IR and its inputs (templates).
    | Sub of workflow: Json * inputs: Json
    /// A node kind an extension contributes (`workflow-node`, T304c): its name (`<id>` or
    /// `<extension>/<id>`) and its settings (templates in their strings).
    | Ext of kind: string * settings: Json
    /// A wait gate (T306a).
    | Wait of WaitGate
    /// Code run as a node (T407c): its value is the code's result, journaled.
    | Script of ScriptNode

    member this.Name =
        match this with
        | Run _ -> "run"
        | Agent _ -> "agent"
        | Goal _ -> "goal"
        | FanOut _ -> "fanOut"
        | Loop _ -> "loop"
        | Sub _ -> "sub"
        | Ext(kind, _) -> "node " + kind
        | Wait _ -> "wait"
        | Script _ -> "script"

    override this.ToString() = this.Name

/// A graph run inside a node: a fan-out item or a loop iteration.
and Body =
    {
        Nodes: Node list
        /// The body's result (templates); `None`: its only node's value, or every node's value by id.
        Result: Json option
    }

    override this.ToString() = $"body ({this.Nodes.Length} nodes)"

and FanOut =
    {
        /// An expression (a template) giving the list.
        Items: string
        Body: Body
        /// How many items run at once.
        Concurrency: int
        /// The most items it runs; a longer list fails the node.
        MaxItems: int
        Join: Join
    }

    override this.ToString() = $"fan-out over {this.Items}"

and Loop =
    {
        Body: Body
        /// Ends the loop when true (an expression; `result` is the iteration's result).
        Until: string
        Max: int
    }

    override this.ToString() = $"loop until {this.Until}"

/// A wait gate (T306a): a person's approval (a grant request, `timeout` seconds at most), or a timer.
and WaitGate =
    /// `question` (templates) is put to people; `timeout`: seconds before it ends unanswered.
    | Approval of question: string * timeout: int option
    /// `seconds` from when the node starts, or `until` an instant (RFC 3339).
    | Timer of seconds: int option * until: string option

    override this.ToString() =
        match this with
        | Approval(question, _) -> "approval: " + question
        | Timer(Some seconds, _) -> $"timer: {seconds}s"
        | Timer(_, Some until) -> "timer until " + until
        | Timer _ -> "timer"

/// A node of a workflow.
and Node =
    {
        Id: string
        Title: string option
        Kind: NodeKind
        /// Nodes that must end first (besides those its expressions read).
        Needs: string list
        /// It runs only when this is true (a template is allowed).
        When: string option
        /// What it may spend (carved for agents and goals).
        Budget: Budget option
        /// How many more times it runs after failing.
        Retry: int
        /// Its failure does not fail the workflow: its value is `{error}`.
        ContinueOnError: bool
        /// Its work happens in its own worktree (each item's, on a fan-out).
        Isolation: Isolation option
        /// An agent or script node's output type (T304e, T407c): its name and JSON Schema, a type the
        /// workflow declares (`types`) or one given inline; `None`: the agent's own (any value for a script).
        Output: (string * Json) option
        /// The environment it works in (T304f): a spec of host or project config, by name; `None`: where
        /// its graph works (the workspace's, an enclosing node's).
        Env: string option
    }

    member this.Label = this.Title |> Option.defaultValue this.Id

    override this.ToString() = $"{this.Id} ({this.Kind})"

/// A safe output a workflow declares (T405, spec §8.5): a kind its agents may ask for (`lem.outputs.<kind>`),
/// at most `Max` times, applied after the graph by the applier that serves its target.
type OutputDecl =
    {
        Kind: string
        Max: int
        /// Where it goes (`host/owner/repo`); `None`: the workspace's `origin` remote.
        Target: string option
        /// Stop at the preview: nothing is applied.
        Staged: bool
        /// A person approves each one before it is applied (`safeOutput.apply` on `<kind>/<target>`).
        Approval: bool
    }

    override this.ToString() = $"{this.Kind} (max {this.Max})"

/// A plain-code workflow's code (T403).
type WorkflowScript =
    {
        /// `typescript`.
        Language: string
        Code: string
        /// The file it came from, for messages.
        Path: string option
    }

    override this.ToString() =
        $"{this.Language} ({this.Code.Length} chars)"

/// A workflow (spec §8.3): what every authoring form compiles to.
type Workflow =
    {
        Name: string
        Description: string option
        Inputs: InputSpec list
        Budget: Budget
        /// Told to every agent and goal of the workflow.
        Instructions: string option
        /// In the order written.
        Nodes: Node list
        /// The run's output (templates in its strings); `None`: every node's value by id.
        Result: Json option
        /// Offered as a command of its own (`/<name>` in the TUI) when it is in the catalog.
        Command: bool
        /// Types it declares for its agents' outputs (T304e): JSON Schemas by name.
        Types: (string * Json) list
        /// Safe outputs its agents may ask for (T405).
        Outputs: OutputDecl list
        /// A plain-code workflow (T403): its TypeScript, run by the deterministic worker; then it has no
        /// nodes, and each `lem.*` call of the code is a node of its own as it runs.
        Script: WorkflowScript option
    }

    override this.ToString() =
        $"workflow {this.Name} ({this.Nodes.Length} nodes)"

/// A validated workflow: its nodes' dependencies and the waves they run in.
type Plan =
    {
        Workflow: Workflow
        /// Each node's dependencies: its `needs` and the nodes its expressions read.
        Dependencies: Map<string, string list>
        /// Nodes by the length of their longest chain of dependencies, in the order written.
        Waves: string list list
    }

    member this.Node(id: string) =
        this.Workflow.Nodes |> List.find (fun n -> n.Id = id)

    override this.ToString() =
        $"plan of {this.Workflow.Name} ({this.Waves.Length} waves)"

/// What validation knows of an extension's node kind: JSON Schemas of its settings and its output.
type ExtNodeInfo =
    {
        Settings: Json option
        Output: Json option
    }

    override _.ToString() = "extension node"

/// What a validation needs to know of the host: the agents and their output types.
type Catalogs =
    {
        AgentExists: string -> bool
        /// The schema of an agent's output, if known.
        AgentOutput: string -> Schema option
        /// Whether a workspace-copy provider is installed.
        CopyProviderExists: string -> bool
        /// A workflow of the catalog by name (`sub` by name), as its IR.
        WorkflowNamed: string -> Json option
        /// Whether config has an environment spec of this name (a node's `env`, T304f).
        EnvExists: string -> bool
        /// A safe-output kind's intent schema, if the kind is installed (T405).
        OutputKind: string -> Json option
        /// An extension's node kind by name (`node`).
        ExtNode: string -> ExtNodeInfo option
        /// Whether a runtime serves script nodes of this language (T407da): `typescript` the worker's,
        /// others a workflow format's.
        ScriptLanguage: string -> bool
    }

    override _.ToString() = "catalogs"
