namespace Lem.Agents

open Lem.Contracts

/// One invocation of an agent, as its run records it (`RunSpec.Input`): enough to start, resume and
/// attenuate its child session after a restart.
/// The safe outputs a workflow's agent may ask for (T405): the workflow's run, where its intents are
/// recorded, and each kind with the most the workflow allows.
type OutputsLink =
    {
        Run: string
        Kinds: (string * int) list
    }

    override this.ToString() = $"outputs of {this.Run}"

/// The goal a worker's session works for (T214b): the goal's run, and the names of its checks (what a mark
/// on the plan may name, `lem.goal.mark`).
type GoalLink =
    {
        Run: string
        Checks: string list
    }

    override this.ToString() = $"goal {this.Run}"

type Invocation =
    {
        Agent: string
        /// The calling session.
        Caller: string
        /// The child session that does the work.
        Session: string
        /// `fresh`, `shared` or `resume`.
        Context: string
        Input: Json
        Attenuation: Attenuation
        /// The environment its session works in (an isolated workflow node's worktree, T304d); `None`:
        /// the host's workspace.
        Environment: string option
        /// An output type the caller asks for instead of the agent's (a workflow's declared type, T304e):
        /// its name and JSON Schema.
        OutputType: (string * Json) option
        /// The safe outputs it may ask for (an agent node of a workflow that declares some, T405).
        Outputs: OutputsLink option
        /// The goal it works for (a goal's worker, T214b): its session may mark the goal's plan.
        Goal: GoalLink option
    }

    override this.ToString() =
        $"{this.Agent} in {this.Session} for {this.Caller}"

/// What an agent's child session is told, and how its turn's result becomes the agent's output (spec §7.3,
/// §7.4: typed handoffs; the session sees only its instructions and declared input).
[<RequireQualifiedAccess>]
module Invocation =
    /// The evidence kind that carries a typed output in a turn's result.
    [<Literal>]
    let OutputKind = "output"

    /// How many times a session whose output does not fit its type is told why and asked again.
    [<Literal>]
    let Retries = 2

    let codec: Codec<Invocation> =
        let attenuation: Codec<Attenuation> =
            Codec.record {
                let! caps =
                    Codec.field "capabilities" (fun (a: Attenuation) -> a.Capabilities) (Codec.list Codec.string)

                and! bindings =
                    Codec.field "bindings" (fun a -> a.Bindings) (Codec.list Codec.string)

                and! sandbox =
                    Codec.field "sandbox" (fun a -> a.Sandbox) Lem.Sdk.SandboxOverrides.codec

                return
                    {
                        Capabilities = caps
                        Bindings = bindings
                        Sandbox = sandbox
                    }
            }

        Codec.record {
            let! agent = Codec.field "agent" (fun (i: Invocation) -> i.Agent) Codec.string
            and! caller = Codec.field "caller" (fun i -> i.Caller) Codec.string
            and! session = Codec.field "session" (fun i -> i.Session) Codec.string
            and! context = Codec.field "context" (fun i -> i.Context) Codec.string
            and! input = Codec.field "input" (fun i -> i.Input) Codec.json
            and! att = Codec.field "attenuation" (fun i -> i.Attenuation) attenuation
            // Added with workflow isolation (T304d): absent for the host's workspace.
            and! environment =
                Codec.optionalField "environment" (fun i -> i.Environment) Codec.string
            // Added with workflow types (T304e): absent for the agent's own output type.
            and! outputType =
                Codec.optionalField
                    "outputType"
                    (fun i ->
                        i.OutputType
                        |> Option.map (fun (name, schema) ->
                            Json.Object [ "name", Json.String name; "schema", schema ]))
                    Codec.json

            // Added with safe outputs (T405): absent for agents that may ask for none.
            and! outputs =
                Codec.optionalField
                    "outputs"
                    (fun (i: Invocation) ->
                        i.Outputs
                        |> Option.map (fun link ->
                            Json.Object
                                [
                                    "run", Json.String link.Run
                                    "kinds",
                                    Json.Object(link.Kinds |> List.map (fun (kind, max) -> kind, Json.int max))
                                ]))
                    Codec.json

            // Added with goal plans (T214b): absent for agents that work for no goal.
            and! goal =
                Codec.optionalField
                    "goal"
                    (fun (i: Invocation) -> i.Goal)
                    (Codec.record {
                        let! run = Codec.field "run" (fun (g: GoalLink) -> g.Run) Codec.string
                        and! checks = Codec.field "checks" (fun g -> g.Checks) (Codec.list Codec.string)
                        return { Run = run; Checks = checks }
                    })

            return
                {
                    Goal = goal
                    Outputs =
                        outputs
                        |> Option.bind (fun json ->
                            match Json.tryField "run" json, Json.tryField "kinds" json with
                            | Some(Json.String run), Some(Json.Object kinds) ->
                                Some
                                    {
                                        Run = run
                                        Kinds =
                                            kinds
                                            |> List.choose (fun (kind, max) ->
                                                match max with
                                                | Json.Number n ->
                                                    JsonNumber.tryToInt n |> Option.map (fun m -> kind, m)
                                                | _ -> None)
                                    }
                            | _ -> None)
                    Agent = agent
                    Caller = caller
                    Session = session
                    Context = context
                    Input = input
                    Attenuation = att
                    Environment = environment
                    OutputType =
                        outputType
                        |> Option.bind (fun json ->
                            match Json.tryField "name" json, Json.tryField "schema" json with
                            | Some(Json.String name), Some schema -> Some(name, schema)
                            | _ -> None)
                }
        }
        |> Codec.named "AgentInvocation"

    /// The first prompt of an invocation's session: the agent's instructions, its input, its checks, and
    /// how to hand back its output.
    let prompt
        (agent: AgentDef)
        (inputType: string)
        (outputType: string)
        (outputSchema: Schema)
        (input: Json)
        : string =
        let inputText =
            match input with
            | Json.String text when inputType = Handoffs.DefaultInput -> text
            | json -> "```json\n" + Json.serializeIndented json + "\n```"

        let ensure =
            match agent.Ensure with
            | [] -> ""
            | checks ->
                "\n\n## Before you finish, make sure\n\n"
                + (checks |> List.map (fun c -> "- " + c) |> String.concat "\n")

        let handBack =
            if outputType = Handoffs.DefaultOutput then
                "Finish with `done`: the summary says what you did, the evidence what shows it."
            else
                $"Finish with `done`, and put your output in an evidence item of kind `{OutputKind}` whose `detail` is a {outputType}:\n\n```\n{Schema.render outputSchema}\n```"

        $"You are the `{agent.Name}` agent: {agent.Description}\n\n{agent.Instructions}\n\n## Your input ({inputType})\n\n{inputText}{ensure}\n\n## Handing back\n\n{handBack}"

    /// The output of a turn that finished `done`, read into the output type: `TaskResult` from the result
    /// itself, other types from its `output` evidence. The issues say what to fix.
    let output
        (outputType: HandoffType)
        (summary: string)
        (evidence: (string * string * Json) list)
        : Result<Json, string> =
        if outputType.Name = Handoffs.DefaultOutput then
            let items =
                evidence
                |> List.map (fun (kind, text, _) ->
                    Json.Object [ "kind", Json.String kind; "summary", Json.String text ])

            outputType.Read(Json.Object [ "summary", Json.String summary; "evidence", Json.Array items ])
            |> Result.mapError Issue.render
        else
            match evidence |> List.tryFind (fun (kind, _, _) -> kind = OutputKind) with
            | None -> Error $"no evidence of kind {OutputKind} with the {outputType.Name} in its detail"
            | Some(_, _, detail) ->
                outputType.Read detail
                |> Result.mapError (fun issues -> $"the {OutputKind} is not a {outputType.Name}: {Issue.render issues}")

    /// What a session whose output did not fit is told.
    let retry (outputType: string) (problem: string) : string =
        $"Your result cannot be handed back: {problem}. Finish again with an evidence item of kind `{OutputKind}` whose detail is a {outputType}."
