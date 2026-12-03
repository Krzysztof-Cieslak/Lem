namespace Lem.Agents

open Lem.Contracts
open Lem.Sdk

/// Which model an agent runs on (spec §7.1): a role the host's profile resolves (`review`), or a model.
[<RequireQualifiedAccess>]
type ModelChoice =
    | Role of role: string
    | Ref of model: string

    override this.ToString() =
        match this with
        | Role role -> "role " + role
        | Ref model -> model

/// What an invocation's child session starts from (spec §7.1, §7.4: fresh by default).
[<RequireQualifiedAccess>]
type ContextPolicy =
    /// A new session that sees only the agent's instructions and its declared input.
    | Fresh
    /// The session of an earlier invocation with this key, prompted again (a new one the first time).
    | Resume of key: string
    /// A fork of the caller's session: the child sees what the caller saw.
    | Shared

    override this.ToString() =
        match this with
        | Fresh -> "fresh"
        | Resume key -> "resume " + key
        | Shared -> "shared"

/// An agent's budget per invocation (spec §7.2 `budget: { usd: 2, turns: 30 }`): `turns` are the model
/// calls of its session (CodeAct's steps).
type AgentBudget =
    {
        Usd: decimal option
        Turns: int option
        Tokens: int64 option
        /// Seconds of wall-clock time.
        Wall: int64 option
    }

    override this.ToString() =
        [
            this.Usd |> Option.map (fun usd -> "$" + string usd)
            this.Turns |> Option.map (fun turns -> string turns + " turns")
            this.Tokens |> Option.map (fun tokens -> string tokens + " tokens")
            this.Wall |> Option.map (fun wall -> string wall + "s")
        ]
        |> List.choose id
        |> function
            | [] -> "unlimited"
            | parts -> String.concat ", " parts

module AgentBudget =
    let unlimited: AgentBudget =
        {
            Usd = None
            Turns = None
            Tokens = None
            Wall = None
        }

    /// The run budget of one invocation: turns are the session's steps, counted by its strategy; the
    /// run counts its own steps (one per invocation step), so it gets no step limit.
    let toRun (budget: AgentBudget) : Lem.Runs.Budget =
        {
            Usd = budget.Usd
            Tokens = budget.Tokens
            Steps = None
            WallSeconds = budget.Wall
        }

/// Where a definition came from; a later layer replaces an agent of the same name.
[<RequireQualifiedAccess>]
type AgentSource =
    | BuiltIn
    /// The host's agents directory.
    | Host of path: string
    /// An extension's `agent` contribution.
    | Extension of extension: string
    /// Imported from another tool's agent file.
    | Imported of tool: string * path: string
    /// The project's `.lem/agents`.
    | Project of path: string

    member this.Layer =
        match this with
        | BuiltIn -> 0
        | Host _ -> 1
        | Extension _ -> 2
        | Imported _ -> 3
        | Project _ -> 4

    override this.ToString() =
        match this with
        | BuiltIn -> "built-in"
        | Host path -> "host " + path
        | Extension extension -> "extension " + extension
        | Imported(tool, path) -> tool + " " + path
        | Project path -> "project " + path

/// An agent (spec §7.1): a value. Its instructions and declared input are all its child session sees.
type AgentDef =
    {
        /// Lowercase letters, digits and `-`: also its binding (`lem.agents.<name>` in camelCase).
        Name: string
        Description: string
        /// The handoff type of its input (`Handoffs`); `None`: a task as a string.
        Input: string option
        /// The handoff type of its output; `None`: `TaskResult`.
        Output: string option
        /// `None`: the caller's session's model.
        Model: ModelChoice option
        /// What it may use (`Capabilities`); `None`: what its caller may.
        Capabilities: string list option
        /// What its sandbox takes away from the environment's.
        Sandbox: SandboxOverrides
        Context: ContextPolicy
        Budget: AgentBudget
        /// Checks of the result, in words: the agent is told to meet them before it finishes.
        Ensure: string list
        /// The instructions (the Markdown body).
        Instructions: string
        Source: AgentSource
    }

    override this.ToString() = $"agent {this.Name} ({this.Source})"

/// A problem with an agent definition, where it came from and why it was left out.
type AgentIssue =
    {
        Source: string
        Message: string
    }

    override this.ToString() = this.Source + ": " + this.Message
