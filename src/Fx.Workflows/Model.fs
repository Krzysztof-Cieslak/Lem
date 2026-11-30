namespace Fx.Workflows

open Fx.Contracts
open Fx.Runs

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

/// What a node does.
[<RequireQualifiedAccess>]
type NodeKind =
    /// A command line run in the workspace (a template).
    | Run of command: string
    /// An agent invoked with an input (templates in its strings).
    | Agent of agent: string * input: Json * context: AgentContext
    /// A goal (its JSON, templates in its strings) run as a child run of kind `goal`.
    | Goal of spec: Json

    member this.Name =
        match this with
        | Run _ -> "run"
        | Agent _ -> "agent"
        | Goal _ -> "goal"

    override this.ToString() = this.Name

/// A node of a workflow.
type Node =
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
    }

    member this.Label = this.Title |> Option.defaultValue this.Id

    override this.ToString() = $"{this.Id} ({this.Kind})"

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

/// What a validation needs to know of the host: the agents and their output types.
type Catalogs =
    {
        AgentExists: string -> bool
        /// The schema of an agent's output, if known.
        AgentOutput: string -> Schema option
    }

    override _.ToString() = "catalogs"
