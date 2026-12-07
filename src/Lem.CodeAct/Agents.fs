namespace Lem.CodeAct

open System
open Lem.Contracts
open Lem.Effects
open Lem.Kernel
open Lem.Interpreters
open Lem.Sessions
open Lem.Prompt

/// An agent a session may invoke (spec §7.3), as its cells see it: `lem.agents.<Binding>(input, options?)`.
type AgentInfo =
    {
        /// The agent's name (`code-reviewer`).
        Name: string
        /// Its binding: the name in camelCase (`codeReviewer`).
        Binding: string
        Description: string
        InputType: string
        Input: Schema
        OutputType: string
        Output: Schema
    }

    override this.ToString() =
        $"{this.Name}({this.InputType}) -> {this.OutputType}"

/// A safe output a workflow's agent may ask for (T405), as its cells see it: `lem.outputs.<Binding>(intent)`.
type OutputInfo =
    {
        /// The kind (`create-pull-request`).
        Kind: string
        /// Its binding: the kind in camelCase (`createPullRequest`).
        Binding: string
        Description: string
        Intent: Schema
        /// How many the workflow allows.
        Max: int
    }

    override this.ToString() = $"{this.Kind} (max {this.Max})"

/// The goal a session's worker works for (T214b), as its cells see it: `lem.goal.mark(item, options?)`.
type GoalInfo =
    {
        /// The goal's run.
        Run: string
        /// The names of the goal's checks: what a mark may name.
        Checks: string list
    }

    override this.ToString() = $"goal {this.Run}"

/// What an invocation's child session starts from; `Default` is the agent's own policy.
[<RequireQualifiedAccess>]
type AgentContext =
    | Default
    | Fresh
    | Shared
    /// The session of an earlier invocation (its run), prompted again.
    | Resume of run: string

    override this.ToString() =
        match this with
        | Default -> "default"
        | Fresh -> "fresh"
        | Shared -> "shared"
        | Resume run -> "resume " + run

/// An invocation, as the hands ask for it.
type AgentCall =
    {
        /// The calling session.
        Session: string
        Agent: string
        Input: Json
        Context: AgentContext
    }

    override this.ToString() = $"{this.Agent} from {this.Session}"

/// How an invocation ended well: its run, the summary and the output, read into the agent's output type.
type AgentAnswer =
    {
        Agent: string
        Run: string
        Summary: string
        Output: Json
    }

    override this.ToString() =
        $"{this.Agent} (run {this.Run}): {this.Summary}"

/// A run a session's host call started and waited for, which the cell that waited stopped waiting for
/// (T304k): it goes on, and the session is told when it ends.
type AbandonedRun =
    {
        Run: string
        /// `workflow` or `agent`.
        Kind: string
        /// The workflow's name, or the agent's.
        Label: string
        /// The session told of its end when it is not the calling one: for an agent's session, the session
        /// the agent acts for (T304k), as its notes go there (T304j). An invocation ends with its turn, so
        /// its own session is not woken for it.
        ToldTo: string option
    }

    override this.ToString() =
        $"{this.Run} ({this.Kind} {this.Label})"

/// The agents a session's hands may invoke (spec §7, T213), and what the session's own agent may use. A
/// capability of the hands, like their jobs: an invocation is data in and out, so a recording journals
/// what it answered and replay answers from the journal without starting a child session.
[<NoEquality; NoComparison>]
type Agents<'K> =
    {
        /// The agents the session may invoke (its catalog, attenuated by what it may use).
        List: AgentInfo list
        /// The bindings the session's kernel declares (exact paths, or `group.*`); `None`: every binding
        /// (a session that is no agent's).
        Allowed: string list option
        /// Invokes an agent and waits for its result; `Error` says why it did not finish well.
        Invoke: AgentCall -> Eff<'K, Result<AgentAnswer, string>>
        /// The safe outputs its workflow lets it ask for (T405); none outside workflows.
        Outputs: OutputInfo list
        /// Records a safe output's intent in the workflow's run (applied after the workflow): what was
        /// recorded, or why not.
        Emit: string -> Json -> Eff<'K, Result<Json, string>>
        /// Runs a workflow the model wrote (`lem.workflow.run`, T403): `{code, inputs}` in, `{run, output}`
        /// out once it ends, or why it did not complete.
        RunWorkflow: Json -> Eff<'K, Result<Json, string>>
        /// Whether the session's cells get `workflow.run` (T403): sessions of a host that has the worker.
        Workflows: bool
        /// The goal the session works for (a goal's worker, T214b): its cells get `goal.mark`.
        Goal: GoalInfo option
        /// Records a mark on the goal's plan (`{item, done, checks}`) in the worker's run: a receipt, or why
        /// not.
        Mark: Json -> Eff<'K, Result<Json, string>>
        /// Whether the session works for a run (an agent's invocation, T304j): its cells get `notify`.
        Notifies: bool
        /// Posts a progress note on the run the session works for (`lem.notify`, T304j): the person and the
        /// session the run acts for see it while the run goes on. What was recorded, or why not.
        Notify: string -> Eff<'K, Result<Json, string>>
        /// The runs the session's host calls started and still wait for, abandoned now (T304k): the cell
        /// that waited was stopped. They go on; the session watches them (`WatchRun`, recorded before
        /// this answers) and is told when each ends.
        Abandon: Eff<'K, AbandonedRun list>
        /// A cell starts (T304k): the runs earlier cells stopped waiting for (an interrupt, a kernel that
        /// died) were theirs; no later receipt names them (`Abandon`).
        Begin: Eff<'K, unit>
    }

    override this.ToString() = $"agents ({this.List.Length})"

[<RequireQualifiedAccess>]
module Agents =
    /// Hands without agents: every binding, none to invoke.
    let none<'K> : Agents<'K> =
        {
            List = []
            Allowed = None
            Invoke = fun call -> EffResult.error $"no agent {call.Agent} here"
            Outputs = []
            Emit = fun kind _ -> EffResult.error $"no safe output {kind} here"
            RunWorkflow = fun _ -> EffResult.error "no workflows here"
            Workflows = false
            Goal = None
            Mark = fun _ -> EffResult.error "this session works for no goal"
            Notifies = false
            Notify = fun _ -> EffResult.error "this session works for no run: there is no run to notify"
            Abandon = Eff.ret []
            Begin = Eff.unit
        }

    /// Whether a binding's path is allowed (exact paths, or `group.*`).
    let allows (allowed: string list option) (path: string) : bool =
        match allowed with
        | None -> true
        | Some patterns ->
            patterns
            |> List.exists (fun pattern ->
                if pattern.EndsWith ".*" then
                    path.StartsWith(pattern.Substring(0, pattern.Length - 1), StringComparison.Ordinal)
                else
                    pattern = path)

/// A session's agents as the strategy knows them: the hands' of the current turn.
[<Sealed>]
type SessionAgents<'K>() =
    let gate = obj ()
    let mutable mentioned: string list = []
    let mutable invoked: Set<string> = Set.empty

    member val Hands: Agents<'K> = Agents.none with get, set

    /// The agents the person asked for in this turn's prompts (`@name`), in order.
    member _.Mentioned = lock gate (fun () -> mentioned)

    /// The agents this turn invoked and that finished well.
    member _.Invoked = lock gate (fun () -> invoked)

    /// A turn starts: nothing mentioned or invoked yet.
    member _.Begin() =
        lock gate (fun () ->
            mentioned <- []
            invoked <- Set.empty)

    member _.Mention(names: string list) =
        lock gate (fun () -> mentioned <- mentioned @ (names |> List.filter (fun n -> not (List.contains n mentioned))))

    member _.Done(name: string) =
        lock gate (fun () -> invoked <- invoked.Add name)

    override _.ToString() = "session agents"

/// The JSON of agents' values: what recording journals and hands' info keeps.
[<RequireQualifiedAccess>]
module AgentCodecs =
    let info: Codec<AgentInfo> =
        Codec.record {
            let! name = Codec.field "name" (fun (a: AgentInfo) -> a.Name) Codec.string
            and! binding = Codec.field "binding" (fun a -> a.Binding) Codec.string
            and! description = Codec.field "description" (fun a -> a.Description) Codec.string
            and! inputType = Codec.field "inputType" (fun a -> a.InputType) Codec.string
            and! input = Codec.field "input" (fun a -> a.Input) Lem.Contracts.Codecs.schema
            and! outputType = Codec.field "outputType" (fun a -> a.OutputType) Codec.string
            and! output = Codec.field "output" (fun a -> a.Output) Lem.Contracts.Codecs.schema

            return
                {
                    Name = name
                    Binding = binding
                    Description = description
                    InputType = inputType
                    Input = input
                    OutputType = outputType
                    Output = output
                }
        }
        |> Codec.named "AgentInfo"

    let context: Codec<AgentContext> =
        Codec.union "kind" {
            let! byDefault = Codec.case0 "default" AgentContext.Default
            and! fresh = Codec.case0 "fresh" AgentContext.Fresh
            and! shared = Codec.case0 "shared" AgentContext.Shared

            and! resume =
                Codec.case1 "resume" AgentContext.Resume (Field.required "run" Codec.string)

            return
                fun value ->
                    match value with
                    | AgentContext.Default -> byDefault
                    | AgentContext.Fresh -> fresh
                    | AgentContext.Shared -> shared
                    | AgentContext.Resume run -> resume run
        }
        |> Codec.named "AgentContext"

    let call: Codec<AgentCall> =
        Codec.record {
            let! session = Codec.field "session" (fun (c: AgentCall) -> c.Session) Codec.string
            and! agent = Codec.field "agent" (fun c -> c.Agent) Codec.string
            and! input = Codec.field "input" (fun c -> c.Input) Codec.json
            and! ctx = Codec.field "context" (fun c -> c.Context) context

            return
                {
                    Session = session
                    Agent = agent
                    Input = input
                    Context = ctx
                }
        }
        |> Codec.named "AgentCall"

    let answer: Codec<AgentAnswer> =
        Codec.record {
            let! agent = Codec.field "agent" (fun (a: AgentAnswer) -> a.Agent) Codec.string
            and! run = Codec.field "run" (fun a -> a.Run) Codec.string
            and! summary = Codec.field "summary" (fun a -> a.Summary) Codec.string
            and! output = Codec.field "output" (fun a -> a.Output) Codec.json

            return
                {
                    Agent = agent
                    Run = run
                    Summary = summary
                    Output = output
                }
        }
        |> Codec.named "AgentAnswer"

    /// An invocation's outcome, as journaled.
    let outcome: Codec<Result<AgentAnswer, string>> =
        Codec.union "kind" {
            let! ok = Codec.caseOf "ok" Ok answer
            and! failed = Codec.case1 "error" Error (Field.required "reason" Codec.string)

            return
                fun value ->
                    match value with
                    | Ok a -> ok a
                    | Error reason -> failed reason
        }

    /// A safe output as hands declare it (T405), for journals.
    let output: Codec<OutputInfo> =
        Codec.record {
            let! kind = Codec.field "kind" (fun (o: OutputInfo) -> o.Kind) Codec.string
            and! binding = Codec.field "binding" (fun o -> o.Binding) Codec.string

            and! description =
                Codec.defaultField "description" (fun o -> o.Description) "" Codec.string

            and! intent = Codec.field "intent" (fun o -> o.Intent) Lem.Contracts.Codecs.schema
            and! max = Codec.field "max" (fun o -> o.Max) Codec.int

            return
                {
                    Kind = kind
                    Binding = binding
                    Description = description
                    Intent = intent
                    Max = max
                }
        }

    /// A safe output's emit (T405), as the journal records it: `{kind, intent}` in, the recorded value or why not.
    let emit: Codec<string * Json> =
        Codec.record {
            let! kind = Codec.field "kind" fst Codec.string
            and! intent = Codec.field "intent" snd Codec.json
            return kind, intent
        }

    /// The goal a worker's hands work for (T214b), for journals.
    let goal: Codec<GoalInfo> =
        Codec.record {
            let! run = Codec.field "run" (fun (g: GoalInfo) -> g.Run) Codec.string
            and! checks = Codec.field "checks" (fun g -> g.Checks) (Codec.list Codec.string)
            return { Run = run; Checks = checks }
        }

    /// What `Agents.Abandon` answers (T304k).
    let abandoned: Codec<AbandonedRun list> =
        Codec.list (
            Codec.record {
                let! run = Codec.field "run" (fun (r: AbandonedRun) -> r.Run) Codec.string
                and! kind = Codec.field "kind" (fun r -> r.Kind) Codec.string
                and! label = Codec.field "label" (fun r -> r.Label) Codec.string
                and! toldTo = Codec.optionalField "toldTo" (fun r -> r.ToldTo) Codec.string

                return
                    {
                        Run = run
                        Kind = kind
                        Label = label
                        ToldTo = toldTo
                    }
            }
        )

    let emitted: Codec<Result<Json, string>> =
        Codec.union "kind" {
            let! ok = Codec.case1 "ok" Ok (Field.required "value" Codec.json)
            and! failed = Codec.case1 "error" Error (Field.required "reason" Codec.string)

            return
                fun value ->
                    match value with
                    | Ok v -> ok v
                    | Error reason -> failed reason
        }

/// `lem.agents.<name>(input, options?)` and `lem.agents.list()` (spec §7.3): typed by the agent's input and
/// output types. The result is data with a handle in it (T213): `{ agent, summary, output, run }`, `run` an
/// `AgentRun` handle a later call can resume (`{ resume: result.run }`).
[<RequireQualifiedAccess>]
module AgentBindings =
    let groups: (string * string) list =
        [
            "agents",
            "Specialized agents (spec §7): each call runs the agent in a child session of its own, with only the input you give it, and returns its typed result."
            "workflow",
            "Workflows you write (spec §8.4): `workflow.run(code, inputs?)` runs TypeScript as a workflow in a deterministic worker: each `lem.*` call of the code (`lem.run`, `lem.agent`, `lem.goal`, `lem.workflow`, `lem.approval`, `lem.timer`, `lem.all`) is a durable step of its run. No Date.now, Math.random, timers, imports or network in the code."
            "outputs",
            "Safe outputs your workflow declares (spec §8.5): each call records an intent (a pull request, an issue, a comment); the workflow applies them after it ends, so nothing outside changes now."
            "goal",
            "The goal you work for (spec §8.2): `goal.mark(item, options?)` keeps its plan. A mark is provisional: the harness keeps an item done only if the checks the mark names pass after your turn."
        ]

    /// The kind of the handles of invocations.
    let runKind (table: HandleTable<string>) : HandleKind<string> =
        HandleKind.create "AgentRun" "An agent's invocation: resume its session with `{ resume: run }`." table

    let private schemaOf (schema: Schema) : Codec<Json> = Codec.create schema id Ok

    let private optionsSchema (kind: HandleKind<string>) : Schema =
        let context =
            Codec.enum [ "fresh", "fresh"; "shared", "shared" ]
            |> Codec.describe "fresh: a new session (the default for most agents); shared: a fork of this one."

        let codec: Codec<string option * Json option> =
            Codec.record {
                let! ctx = Codec.optionalField "context" fst context

                and! resume =
                    Codec.optionalField
                        "resume"
                        snd
                        (schemaOf kind.Schema
                         |> Codec.describe "An earlier result's run: prompt its session again.")

                return ctx, resume
            }
            |> Codec.named "AgentOptions"

        codec.Schema

    let private resultSchema (agent: AgentInfo) (kind: HandleKind<string>) : Schema =
        let codec: Codec<string * string * Json * Json> =
            Codec.record {
                let! name = Codec.field "agent" (fun (a, _, _, _) -> a) Codec.string
                and! summary = Codec.field "summary" (fun (_, s, _, _) -> s) Codec.string
                and! output = Codec.field "output" (fun (_, _, o, _) -> o) (schemaOf agent.Output)
                and! run = Codec.field "run" (fun (_, _, _, r) -> r) (schemaOf kind.Schema)
                return name, summary, output, run
            }
            |> Codec.describe $"What {agent.Name} returned."
            |> Codec.named ("AgentResult_" + agent.Binding)

        codec.Schema

    let private invalid (message: string) : Result<'T, HostCallError> =
        Error(HostCallError.InvalidArguments [ Issue.create message ])

    /// Reads `options`: `{ context?: "fresh" | "shared", resume?: AgentRun }` (the run inside data).
    let private contextOf (kind: HandleKind<string>) (value: Value option) : Result<AgentContext, HostCallError> =
        let named (json: Json) =
            match Json.tryField "context" json with
            | None
            | Some Json.Null -> Ok AgentContext.Default
            | Some(Json.String "fresh") -> Ok AgentContext.Fresh
            | Some(Json.String "shared") -> Ok AgentContext.Shared
            | Some other -> invalid $"options.context: expected fresh or shared, got {Json.serialize other}"

        match value with
        | None
        | Some(Value.Inline Json.Null) -> Ok AgentContext.Default
        | Some(Value.Inline json) ->
            match Json.tryField "resume" json with
            | Some value when value <> Json.Null ->
                invalid "options.resume: expected an AgentRun handle (an earlier result's run)"
            | _ -> named json
        | Some(Value.Data(json, refs)) ->
            match refs with
            | [ {
                    Path = [ PathSegment.Key "resume" ]
                    Value = Value.Handle(id, _, _)
                } ] ->
                match HandleTable.resolveAs kind.Table kind.Type id with
                | Ok run -> Ok(AgentContext.Resume run)
                | Error e -> invalid $"options.resume: {e}"
            | _ ->
                named json
                |> Result.bind (fun _ -> invalid "options: only resume may be a reference")
        | Some(Value.Handle _) -> invalid "options: expected { context?, resume? }, got a handle (pass { resume: run })"
        | Some(Value.Blob _) -> invalid "options: expected { context?, resume? }, got a blob"

    /// The binding of one agent.
    let invoke<'K when 'K :> IIds>
        (session: string)
        (agents: SessionAgents<'K>)
        (kind: HandleKind<string>)
        (agent: AgentInfo)
        : HostBinding<'K> =
        {
            Decl =
                {
                    Path = "agents." + agent.Binding
                    Description = Some $"{agent.Description} Takes {agent.InputType}, returns {agent.OutputType}."
                    Params =
                        [
                            {
                                Name = "input"
                                Description =
                                    Some $"What {agent.Name} works on ({agent.InputType}): all its session sees."
                                Schema = agent.Input
                                Optional = false
                            }
                            {
                                Name = "options"
                                Description =
                                    Some
                                        "How its session starts: fresh, shared (a fork of this session), or resume an earlier run."
                                Schema = optionsSchema kind
                                Optional = true
                            }
                        ]
                    Returns = resultSchema agent kind
                }
            Invoke =
                fun args ->
                    let input =
                        match List.tryItem 0 args with
                        | Some(Value.Inline json) -> Ok json
                        | Some(Value.Data(_, refs)) ->
                            invalid
                                $"input: an agent's session cannot use this session's references ({refs.Length} inside the input): pass data"
                        | Some(Value.Handle _)
                        | Some(Value.Blob _) ->
                            invalid "input: an agent's session cannot use this session's references: pass data"
                        | None -> invalid "input: required"

                    match input, contextOf kind (List.tryItem 1 args) with
                    | Error e, _
                    | _, Error e -> EffResult.error e
                    | Ok json, Ok context ->
                        eff {
                            match!
                                agents.Hands.Invoke
                                    {
                                        Session = session
                                        Agent = agent.Name
                                        Input = json
                                        Context = context
                                    }
                            with
                            | Error reason -> return Error(HostCallError.Failed("agentFailed", reason, None))
                            | Ok answer ->
                                agents.Done agent.Name

                                let preview: Preview =
                                    Preview.text Limits.defaults $"{answer.Agent} run {answer.Run}: {answer.Summary}"

                                let! handle = HandleTable.issue kind.Table kind.Type preview answer.Run

                                return
                                    Ok(
                                        Value.Data(
                                            Json.Object
                                                [
                                                    "agent", Json.String answer.Agent
                                                    "summary", Json.String answer.Summary
                                                    "output", answer.Output
                                                    "run", Json.Null
                                                ],
                                            [
                                                {
                                                    Path = [ PathSegment.Key "run" ]
                                                    Value = handle
                                                }
                                            ]
                                        )
                                    )
                        }
        }

    let private camel (name: string) =
        let parts = name.Split('-', StringSplitOptions.RemoveEmptyEntries)

        parts
        |> Array.mapi (fun i p ->
            if i = 0 then
                p
            else
                string (Char.ToUpperInvariant p[0]) + p.Substring 1)
        |> String.concat ""

    /// What the model is told of the agents the person asked for (`@name`): to invoke each before it finishes.
    let note (agents: AgentInfo list) : Block =
        let lines =
            agents
            |> List.map (fun agent ->
                $"`{agent.Name}` ({agent.InputType} -> {agent.OutputType}): call `lem.agents.{agent.Binding}(...)` with the input it needs")

        {
            Id = "note:agents"
            Version = None
            Pieces =
                [
                    Piece.Text(
                        "[The person asked for "
                        + (if agents.Length = 1 then "this agent" else "these agents")
                        + ": "
                        + String.concat "; " lines
                        + ". Invoke "
                        + (if agents.Length = 1 then "it" else "each")
                        + " before you finish, and use what it returns.]"
                    )
                ]
        }

    /// The agents a text mentions (`@name`, at the start or after a space, a name the session's agents
    /// have), in order, once each.
    let mentioned (listed: AgentInfo list) (text: string) : AgentInfo list =
        let isNameChar (c: char) =
            Char.IsAsciiLetterLower c || Char.IsAsciiDigit c || c = '-'

        let found = ResizeArray<string>()
        let mutable i = 0

        while i < text.Length do
            if text[i] = '@' && (i = 0 || Char.IsWhiteSpace text[i - 1] || text[i - 1] = '(') then
                let mutable j = i + 1

                while j < text.Length && isNameChar text[j] do
                    j <- j + 1

                let name = text.Substring(i + 1, j - i - 1).TrimEnd('-')

                if name <> "" && not (found.Contains name) then
                    found.Add name

                i <- j
            else
                i <- i + 1

        found
        |> Seq.choose (fun name -> listed |> List.tryFind (fun agent -> agent.Name = name))
        |> List.ofSeq

    /// `done` comes after every agent the person asked for was invoked (T213: `@name` in a prompt).
    let ensure (agents: SessionAgents<'K>) (result: TurnResult) : Issue list =
        match result with
        | TurnResult.Done _ ->
            let invoked = agents.Invoked

            agents.Mentioned
            |> List.filter (fun name -> not (invoked.Contains name))
            |> List.map (fun name ->
                Issue.create
                    $"the person asked for the {name} agent: invoke it with lem.agents.{camel name}(...) before you finish")
        | _ -> []

    /// `lem.agents.list()`.
    let list<'K> (agents: SessionAgents<'K>) : HostBinding<'K> =
        let entry: Codec<AgentInfo> =
            Codec.record {
                let! name = Codec.field "name" (fun (a: AgentInfo) -> a.Binding) Codec.string
                and! description = Codec.field "description" (fun a -> a.Description) Codec.string
                and! input = Codec.field "input" (fun a -> a.InputType) Codec.string
                and! output = Codec.field "output" (fun a -> a.OutputType) Codec.string

                return
                    {
                        Name = name
                        Binding = name
                        Description = description
                        InputType = input
                        Input = Codec.json.Schema
                        OutputType = output
                        Output = Codec.json.Schema
                    }
            }
            |> Codec.named "AgentEntry"

        HostBinding.create0
            "agents.list"
            "The agents this session may invoke, with their input and output types."
            (Codec.list entry)
            (fun () -> EffResult.ok agents.Hands.List)

    /// The binding of a safe output (T405): `lem.outputs.<kind>(intent)` records the intent; it is applied
    /// after the workflow, by the applier of its target, so nothing outside changes now.
    let output<'K> (agents: SessionAgents<'K>) (info: OutputInfo) : HostBinding<'K> =
        {
            Decl =
                {
                    Path = "outputs." + info.Binding
                    Description =
                        Some
                            $"{info.Description} Records the intent (at most {info.Max} in this workflow); it is applied after the workflow ends, so nothing changes now."
                    Params =
                        [
                            {
                                Name = "intent"
                                Description = Some $"The {info.Kind}: data only."
                                Schema = info.Intent
                                Optional = false
                            }
                        ]
                    Returns = Codec.json.Schema
                }
            Invoke =
                fun args ->
                    match List.tryItem 0 args with
                    | Some(Value.Inline json) ->
                        agents.Hands.Emit info.Kind json
                        |> Eff.map (
                            Result.map Value.Inline
                            >> Result.mapError (fun reason -> HostCallError.Failed("outputRefused", reason, None))
                        )
                    | Some _ -> Eff.ret (invalid "intent: data only (no references, handles or blobs)")
                    | None -> Eff.ret (invalid "intent: required")
        }

    /// `lem.workflow.run(code, inputs?)` (T403): runs a workflow the model wrote (TypeScript, the body of
    /// `async (lem, inputs) => { ... }` or a file with `export default`) in the deterministic worker, and
    /// waits for its end: `{ run, output }`.
    let runWorkflow<'K> (agents: SessionAgents<'K>) : HostBinding<'K> =
        HostBinding.create2
            "workflow.run"
            "Runs a workflow you write: TypeScript, the body of `async (lem, inputs) => { ... }` (or a file with `export const workflow` and `export default`). Each lem.* call is a durable step: lem.run(command), lem.agent(name, input), lem.goal({objective, verify}), lem.workflow(name, inputs), lem.approval(question), lem.timer(seconds), lem.all([...]). Returns { run, output } once it ends."
            (Arg.required "code" "The workflow's TypeScript." Codec.string,
             Arg.withDefault "inputs" "The workflow's inputs (its `inputs`)." (Json.Object []) Codec.json)
            Codec.json
            (fun (code, inputs) ->
                agents.Hands.RunWorkflow(Json.Object [ "code", Json.String code; "inputs", inputs ])
                |> Eff.map (Result.mapError (fun reason -> HostCallError.Failed("workflowFailed", reason, None))))

    /// `lem.goal.mark(item, options?)` (T214b): marks an item of the goal's plan done (or open again with
    /// `done: false`), naming the checks that show it (all of the goal's by default). The mark is recorded in
    /// the worker's run and is provisional: it sticks only if those checks pass after this iteration.
    let mark<'K> (agents: SessionAgents<'K>) (goal: GoalInfo) : HostBinding<'K> =
        let options: Codec<bool * string list> =
            Codec.record {
                let! isDone =
                    Codec.defaultField
                        "done"
                        fst
                        true
                        (Codec.bool
                         |> Codec.describe "true: the item is done (the default); false: it is open again.")

                and! checks =
                    Codec.defaultField
                        "checks"
                        snd
                        []
                        (Codec.list Codec.string
                         |> Codec.describe "The goal's checks that show the item is done; all of them by default.")

                return isDone, checks
            }
            |> Codec.named "GoalMarkOptions"

        let known = String.concat ", " goal.Checks

        HostBinding.create2
            "goal.mark"
            $"Marks an item of the goal's plan done, naming the checks that show it (the goal's: {known}). Provisional: the item stays done only if those checks pass after this iteration; the next handoff shows the plan."
            (Arg.required
                "item"
                "The plan item, in your words (the same words mark it again)."
                (Codec.string |> Codec.nonEmpty),
             Arg.withDefault "options" "{ done?, checks? }" (true, []) options)
            Codec.string
            (fun (item, (isDone, checks)) ->
                match checks |> List.filter (fun c -> not (List.contains c goal.Checks)) with
                | _ :: _ as unknown ->
                    let names = String.concat ", " unknown

                    EffResult.error (
                        HostCallError.InvalidArguments
                            [
                                Issue.at
                                    [ PathSegment.Key "options"; PathSegment.Key "checks" ]
                                    $"no check {names} in this goal; its checks: {known}"
                            ]
                    )
                | [] when item.Trim() = "" ->
                    EffResult.error (HostCallError.InvalidArguments [ Issue.create "item: empty" ])
                | [] ->
                    let mark =
                        Json.Object
                            [
                                "checks", Json.Array(checks |> List.map Json.String)
                                "done", Json.Bool isDone
                                "item", Json.String(item.Trim())
                            ]

                    agents.Hands.Mark mark
                    |> Eff.map (fun result ->
                        match result with
                        | Ok(Json.String receipt) -> Ok receipt
                        | Ok other -> Ok(Json.serialize other)
                        | Error reason -> Error(HostCallError.Failed("markRefused", reason, None))))

    /// `lem.notify(text)` (T304j): posts a progress note on the run the session works for (an agent's
    /// invocation). The person sees it in the run's timeline, and the session the run acts for gets it at its
    /// next step: it never starts a turn there. Declared only in sessions that work for a run.
    let notify<'K> (agents: SessionAgents<'K>) : HostBinding<'K> =
        HostBinding.create1
            "notify"
            "Posts a short progress note on the run you work for: the person sees it as the run goes on, and the session that started the run reads it at its next step (it never interrupts or starts a turn there). For milestones and findings worth knowing before you finish; your result still goes in finish."
            (Arg.required "text" "The note: a line or a few, plain text." (Codec.string |> Codec.nonEmpty))
            Codec.json
            (fun text ->
                if text.Trim() = "" then
                    EffResult.error (HostCallError.InvalidArguments [ Issue.create "text: empty" ])
                else
                    agents.Hands.Notify(text.Trim())
                    |> Eff.map (Result.mapError (fun reason -> HostCallError.Failed("notifyRefused", reason, None))))

    /// The agents bindings of a session, for the agents its hands list now, its safe outputs, and the plan of
    /// the goal it works for.
    let all<'K when 'K :> IIds>
        (session: string)
        (agents: SessionAgents<'K>)
        (kind: HandleKind<string>)
        : HostBinding<'K> list =
        let invokes =
            match agents.Hands.List with
            | [] -> []
            | listed -> list agents :: (listed |> List.map (invoke session agents kind))

        invokes
        @ (agents.Hands.Outputs |> List.map (output agents))
        @ (if agents.Hands.Workflows then
               [ runWorkflow agents ]
           else
               [])
        @ (match agents.Hands.Goal with
           | Some goal -> [ mark agents goal ]
           | None -> [])
        @ (if agents.Hands.Notifies then [ notify agents ] else [])
