namespace Lem.Agents

open Lem.Contracts

/// The agents a session can invoke and the handoff types they use. Layers (built-in, host, extensions,
/// imported, project) are added in order; a later layer replaces an agent of the same name.
type Catalog =
    {
        /// By name.
        Agents: AgentDef list
        Types: HandoffType list
        /// Definitions left out, and why.
        Issues: AgentIssue list
    }

    override this.ToString() =
        $"catalog ({this.Agents.Length} agents, {this.Issues.Length} issues)"

[<RequireQualifiedAccess>]
module Catalog =
    /// No agents, the core's types.
    let empty: Catalog =
        {
            Agents = []
            Types = Handoffs.builtIn
            Issues = []
        }

    /// Adds handoff types (an extension's); a type of the same name is replaced.
    let withTypes (types: HandoffType list) (catalog: Catalog) : Catalog =
        let names = types |> List.map _.Name

        { catalog with
            Types =
                (catalog.Types |> List.filter (fun t -> not (List.contains t.Name names)))
                @ types
        }

    let tryFind (name: string) (catalog: Catalog) : AgentDef option =
        catalog.Agents |> List.tryFind (fun agent -> agent.Name = name)

    /// The type an agent takes.
    let inputOf (catalog: Catalog) (agent: AgentDef) : HandoffType option =
        Handoffs.tryFind catalog.Types (defaultArg agent.Input Handoffs.DefaultInput)

    /// The type an agent returns.
    let outputOf (catalog: Catalog) (agent: AgentDef) : HandoffType option =
        Handoffs.tryFind catalog.Types (defaultArg agent.Output Handoffs.DefaultOutput)

    let private issue (source: string) (message: string) : AgentIssue = { Source = source; Message = message }

    /// Adds an agent: checked against the catalog's types (spec §7.3: schemas checked at load). It
    /// replaces an agent of the same name from an earlier or the same layer.
    let add (agent: AgentDef) (catalog: Catalog) : Catalog =
        let missing =
            [
                "input", inputOf catalog agent, agent.Input
                "output", outputOf catalog agent, agent.Output
            ]
            |> List.choose (fun (what, found, named) ->
                match found with
                | Some _ -> None
                | None -> Some $"{what}: no handoff type {defaultArg named what}")

        if not missing.IsEmpty then
            { catalog with
                Issues = catalog.Issues @ (missing |> List.map (issue (string agent.Source)))
            }
        else
            match tryFind agent.Name catalog with
            | Some existing when existing.Source.Layer > agent.Source.Layer -> catalog
            | _ ->
                { catalog with
                    Agents =
                        (catalog.Agents |> List.filter (fun a -> a.Name <> agent.Name)) @ [ agent ]
                        |> List.sortBy _.Name
                }

    /// Adds a definition that may have failed to read: its errors become the catalog's issues.
    let addResult (source: string) (result: Result<AgentDef, string list>) (catalog: Catalog) : Catalog =
        match result with
        | Ok agent -> add agent catalog
        | Error errors ->
            { catalog with
                Issues = catalog.Issues @ (errors |> List.map (issue source))
            }

    /// The built-in agents.
    let builtIn: Catalog =
        BuiltIns.all |> List.fold (fun catalog agent -> add agent catalog) empty

    /// The agents for a prompt or a listing: one line each, name, types and description.
    let describe (catalog: Catalog) : string list =
        catalog.Agents
        |> List.map (fun agent ->
            let input = defaultArg agent.Input Handoffs.DefaultInput
            let output = defaultArg agent.Output Handoffs.DefaultOutput
            $"{agent.Name}({input}) -> {output}: {agent.Description}")
