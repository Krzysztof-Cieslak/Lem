namespace Lem.Agents

open Lem.Contracts

/// A type an agent takes or returns (spec §7.3: typed handoffs, schemas checked at load): its name, its
/// schema (the declarations cells see) and its check, which reads JSON into the type's canonical form.
[<NoEquality; NoComparison>]
type HandoffType =
    {
        Name: string
        Description: string
        Schema: Schema
        Read: Json -> Result<Json, Issue list>
    }

    override this.ToString() = "handoff type " + this.Name

/// A piece of evidence of a result: what was checked and what it showed.
type HandoffEvidence = { Kind: string; Summary: string }

/// `TaskRequest`: a task in words, with what the caller knows that helps.
type TaskRequest =
    { Task: string; Context: string option }

/// `TaskResult`: what was done, what shows it, and the files it changed.
type TaskResult =
    {
        Summary: string
        Evidence: HandoffEvidence list
        Changes: string list
    }

/// `ReviewRequest`: a change to review against what it is meant to do.
type ReviewRequest = { Diff: string; Intent: string }

/// One finding of a review, with its evidence (`file:line`).
type Finding =
    {
        File: string
        Line: int option
        Severity: string
        Message: string
        Evidence: string
    }

/// `Review`: the verdict, a summary and the findings.
type Review =
    {
        Verdict: string
        Summary: string
        Findings: Finding list
    }

/// `QaRequest`: a change to test against its intent.
type QaRequest = { Change: string; Intent: string }

/// One check QA ran.
type QaCheck =
    {
        Command: string
        Passed: bool
        Summary: string
    }

/// `QaReport`: whether the change does what it should, and the checks that show it.
type QaReport =
    {
        Verdict: string
        Summary: string
        Checks: QaCheck list
    }

/// `PlanRequest`: a goal to plan for.
type PlanRequest =
    {
        Goal: string
        Constraints: string list
    }

type PlanStep =
    {
        Title: string
        Detail: string
        Verify: string option
    }

/// `Plan`: steps that reach the goal, each with how to check it.
type Plan =
    {
        Summary: string
        Steps: PlanStep list
    }

/// `ExploreRequest`: a question about the code, and where to start looking.
type ExploreRequest =
    { Question: string; Paths: string list }

type Note =
    {
        File: string
        Line: int option
        Note: string
    }

/// `Exploration`: the answer, with the places that show it.
type Exploration = { Answer: string; Findings: Note list }

/// The handoff types of the core (spec §7.2): what the built-in agents take and return, and the types
/// other agents name in their frontmatter. Extensions add theirs to a catalog.
[<RequireQualifiedAccess>]
module Handoffs =
    let private words = Codec.string |> Codec.nonEmpty

    let private evidence: Codec<HandoffEvidence> =
        Codec.record {
            let! kind = Codec.field "kind" (fun (e: HandoffEvidence) -> e.Kind) words
            and! summary = Codec.field "summary" (fun e -> e.Summary) Codec.string
            return { Kind = kind; Summary = summary }
        }
        |> Codec.describe "What was checked and what it showed."
        |> Codec.named "HandoffEvidence"

    let taskRequest: Codec<TaskRequest> =
        Codec.record {
            let! task = Codec.field "task" (fun (r: TaskRequest) -> r.Task) words
            and! context = Codec.optionalField "context" (fun r -> r.Context) Codec.string
            return { Task = task; Context = context }
        }
        |> Codec.describe "A task in words, with what the caller knows that helps."
        |> Codec.named "TaskRequest"

    let taskResult: Codec<TaskResult> =
        Codec.record {
            let! summary = Codec.field "summary" (fun (r: TaskResult) -> r.Summary) words

            and! evidence =
                Codec.defaultField "evidence" (fun r -> r.Evidence) [] (Codec.list evidence)

            and! changes =
                Codec.defaultField "changes" (fun r -> r.Changes) [] (Codec.list Codec.string)

            return
                {
                    Summary = summary
                    Evidence = evidence
                    Changes = changes
                }
        }
        |> Codec.describe "What was done, what shows it, and the files it changed."
        |> Codec.named "TaskResult"

    let reviewRequest: Codec<ReviewRequest> =
        Codec.record {
            let! diff = Codec.field "diff" (fun (r: ReviewRequest) -> r.Diff) words
            and! intent = Codec.field "intent" (fun r -> r.Intent) words
            return { Diff = diff; Intent = intent }
        }
        |> Codec.describe "A change (a diff, or where to find it) to review against what it is meant to do."
        |> Codec.named "ReviewRequest"

    let private finding: Codec<Finding> =
        Codec.record {
            let! file = Codec.field "file" (fun (f: Finding) -> f.File) words

            and! line =
                Codec.optionalField "line" (fun f -> f.Line) (Codec.int |> Codec.atLeast 1)

            and! severity =
                Codec.field
                    "severity"
                    (fun f -> f.Severity)
                    (Codec.enum [ "blocker", "blocker"; "major", "major"; "minor", "minor"; "nit", "nit" ])

            and! message = Codec.field "message" (fun f -> f.Message) words
            and! evidence = Codec.field "evidence" (fun f -> f.Evidence) words

            return
                {
                    File = file
                    Line = line
                    Severity = severity
                    Message = message
                    Evidence = evidence
                }
        }
        |> Codec.describe "A finding, with the code that shows it."
        |> Codec.named "Finding"

    let review: Codec<Review> =
        Codec.record {
            let! verdict =
                Codec.field
                    "verdict"
                    (fun (r: Review) -> r.Verdict)
                    (Codec.enum [ "approve", "approve"; "changes", "changes" ])

            and! summary = Codec.field "summary" (fun r -> r.Summary) words

            and! findings =
                Codec.defaultField "findings" (fun r -> r.Findings) [] (Codec.list finding)

            return
                {
                    Verdict = verdict
                    Summary = summary
                    Findings = findings
                }
        }
        |> Codec.describe "A review: approve, or the changes it needs, with findings."
        |> Codec.named "Review"

    let qaRequest: Codec<QaRequest> =
        Codec.record {
            let! change = Codec.field "change" (fun (r: QaRequest) -> r.Change) words
            and! intent = Codec.field "intent" (fun r -> r.Intent) words
            return { Change = change; Intent = intent }
        }
        |> Codec.describe "A change to test against what it is meant to do."
        |> Codec.named "QaRequest"

    let private qaCheck: Codec<QaCheck> =
        Codec.record {
            let! command = Codec.field "command" (fun (c: QaCheck) -> c.Command) words
            and! passed = Codec.field "passed" (fun c -> c.Passed) Codec.bool
            and! summary = Codec.field "summary" (fun c -> c.Summary) Codec.string

            return
                {
                    Command = command
                    Passed = passed
                    Summary = summary
                }
        }
        |> Codec.named "QaCheck"

    let qaReport: Codec<QaReport> =
        Codec.record {
            let! verdict =
                Codec.field "verdict" (fun (r: QaReport) -> r.Verdict) (Codec.enum [ "pass", "pass"; "fail", "fail" ])

            and! summary = Codec.field "summary" (fun r -> r.Summary) words
            and! checks = Codec.defaultField "checks" (fun r -> r.Checks) [] (Codec.list qaCheck)

            return
                {
                    Verdict = verdict
                    Summary = summary
                    Checks = checks
                }
        }
        |> Codec.describe "Whether the change does what it should, and the checks that show it."
        |> Codec.named "QaReport"

    let planRequest: Codec<PlanRequest> =
        Codec.record {
            let! goal = Codec.field "goal" (fun (r: PlanRequest) -> r.Goal) words

            and! constraints =
                Codec.defaultField "constraints" (fun r -> r.Constraints) [] (Codec.list Codec.string)

            return
                {
                    Goal = goal
                    Constraints = constraints
                }
        }
        |> Codec.describe "A goal to plan for, and what the plan must respect."
        |> Codec.named "PlanRequest"

    let private planStep: Codec<PlanStep> =
        Codec.record {
            let! title = Codec.field "title" (fun (s: PlanStep) -> s.Title) words
            and! detail = Codec.defaultField "detail" (fun s -> s.Detail) "" Codec.string
            and! verify = Codec.optionalField "verify" (fun s -> s.Verify) Codec.string

            return
                {
                    Title = title
                    Detail = detail
                    Verify = verify
                }
        }
        |> Codec.named "PlanStep"

    let plan: Codec<Plan> =
        Codec.record {
            let! summary = Codec.field "summary" (fun (p: Plan) -> p.Summary) words

            and! steps =
                Codec.field "steps" (fun p -> p.Steps) (Codec.list planStep |> Codec.minItems 1)

            return { Summary = summary; Steps = steps }
        }
        |> Codec.describe "Steps that reach the goal, each with how to check it."
        |> Codec.named "Plan"

    let exploreRequest: Codec<ExploreRequest> =
        Codec.record {
            let! question = Codec.field "question" (fun (r: ExploreRequest) -> r.Question) words

            and! paths =
                Codec.defaultField "paths" (fun r -> r.Paths) [] (Codec.list Codec.string)

            return { Question = question; Paths = paths }
        }
        |> Codec.describe "A question about the code, and where to start looking."
        |> Codec.named "ExploreRequest"

    let private note: Codec<Note> =
        Codec.record {
            let! file = Codec.field "file" (fun (n: Note) -> n.File) words

            and! line =
                Codec.optionalField "line" (fun n -> n.Line) (Codec.int |> Codec.atLeast 1)

            and! remark = Codec.field "note" (fun n -> n.Note) words

            return
                {
                    File = file
                    Line = line
                    Note = remark
                }
        }
        |> Codec.named "Note"

    let exploration: Codec<Exploration> =
        Codec.record {
            let! answer = Codec.field "answer" (fun (e: Exploration) -> e.Answer) words

            and! findings =
                Codec.defaultField "findings" (fun e -> e.Findings) [] (Codec.list note)

            return { Answer = answer; Findings = findings }
        }
        |> Codec.describe "The answer, with the places in the code that show it."
        |> Codec.named "Exploration"

    /// A handoff type from a codec: JSON is read with the codec and written back canonical.
    let ofCodec (codec: Codec<'T>) : HandoffType =
        {
            Name = Schema.typeName codec.Schema
            Description = codec.Schema.Description |> Option.defaultValue ""
            Schema = codec.Schema
            Read =
                fun json ->
                    match codec.Decode json with
                    | Ok value -> Ok(codec.Encode value)
                    | Error issues -> Error issues
        }

    /// `string`: a task in words.
    let text: HandoffType =
        { ofCodec Codec.string with
            Name = "string"
            Description = "A task in words."
        }

    /// `json`: any JSON.
    let json: HandoffType =
        { ofCodec Codec.json with
            Name = "json"
            Description = "Any JSON."
        }

    /// The core's types, by name.
    let builtIn: HandoffType list =
        [
            text
            json
            ofCodec taskRequest
            ofCodec taskResult
            ofCodec reviewRequest
            ofCodec review
            ofCodec qaRequest
            ofCodec qaReport
            ofCodec planRequest
            ofCodec plan
            ofCodec exploreRequest
            ofCodec exploration
        ]

    /// The input type of agents that declare none.
    [<Literal>]
    let DefaultInput = "string"

    /// The output type of agents that declare none (spec §7.1: `string -> TaskResult`).
    [<Literal>]
    let DefaultOutput = "TaskResult"

    /// A type declared as JSON Schema (a workflow's `types`, T304e): its schema for prompts and typed
    /// paths, and a check of values against it.
    let ofJsonSchema (name: string) (schema: Json) : HandoffType =
        {
            Name = name
            Description = ""
            Schema = JsonSchemaLite.read schema
            Read =
                fun value ->
                    match JsonSchemaLite.check "$" schema value with
                    | [] -> Ok value
                    | problems -> Error(problems |> List.map Issue.create)
        }

    let tryFind (types: HandoffType list) (name: string) : HandoffType option =
        types |> List.tryFind (fun t -> t.Name = name)
