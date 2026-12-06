/// F# workflows (T407): the `workflow { }` computation expression compiled to the IR and checked by the
/// workflows' own validation; the library's source as `lem.workflow.fsharp` carries it; the format's
/// reading of `dotnet fsi`'s output.
module Lem.Workflows.FSharp.Tests.FSharpWorkflowTests

open Expecto
open Lem.Contracts
open Lem.Workflows
open Lem.Workflows.FSharp

let private parse (workflow: Workflow) : Json =
    match Json.parse workflow.Json with
    | Ok json -> json
    | Error e -> failtest $"{e}"

let private at (path: string list) (json: Json) : Json option =
    path
    |> List.fold (fun j name -> j |> Option.bind (Json.tryField name)) (Some json)

let private catalogs: Catalogs =
    {
        AgentExists = fun name -> List.contains name [ "implementer"; "reviewer"; "planner" ]
        AgentOutput = fun _ -> None
        CopyProviderExists = fun name -> name = "lane"
        WorkflowNamed =
            fun name ->
                if name = "greet" then
                    Json.parse """{"name":"greet","inputs":{"who":"string"},"nodes":{"a":{"run":"echo"}}}"""
                    |> Result.toOption
                else
                    None
        EnvExists = fun _ -> true
        OutputKind = fun _ -> Some(Json.Object [])
        ScriptLanguage = fun language -> language = "typescript"
        ExtNode =
            fun name ->
                if name = "shout" then
                    Some
                        {
                            Settings = None
                            Output =
                                Json.parse """{"type":"object","properties":{"loud":{"type":"string"}}}"""
                                |> Result.toOption
                        }
                else
                    None
    }

let private valid (workflow: Workflow) : Lem.Workflows.Plan =
    match Validate.json catalogs (parse workflow) with
    | Ok plan -> plan
    | Error problems -> failtest $"{problems}"

type Inputs =
    {
        [<Doc "The failing run">]
        RunId: Expr<string>
        [<Default false>]
        Strict: Expr<bool>
        [<Default 3>]
        Tries: Expr<int>
    }

type Shout = { Loud: Expr<string> }

type Classification =
    {
        Kind: Expr<string>
        Confidence: Expr<float>
        Files: Expr<Expr<string> list>
    }

[<Tests>]
let tests =
    testList
        "F# workflows"
        [
            test "a workflow: settings, typed inputs, nodes, typed references as templates and edges, a result" {
                let fixCi =
                    workflow "fix-ci" {
                        do! description "Fix a failing CI run"
                        do! command
                        do! budget 15m
                        do! instructions "Keep changes minimal."
                        let! inputs = inputs<Inputs>()

                        let! logs =
                            run "logs" $"gh run view {inputs.RunId} --log-failed" |> titled "Read the logs"

                        let! fix =
                            goal "fix" $"CI passes: {logs.Output}" [ Check.command "test" "dotnet test" ]
                            |> protect [ "tests/**" ]
                            |> isolated "lane"
                            |> costing 5m

                        let! review =
                            agent<Review> "review" "reviewer" {| diff = fix.Diff; intent = "fix CI" |}

                        let! _ =
                            run "report" $"echo {review.Verdict}"
                            |> whenever (review.Verdict <>. lit "approve" ||. Expr.truthy inputs.Strict)
                            |> retry 1
                            |> continueOnError

                        return
                            {|
                                verdict = review.Verdict
                                tries = inputs.Tries
                            |}
                    }

                let ir = parse fixCi
                Expect.equal fixCi.Name "fix-ci" "the name"
                Expect.equal (at [ "command" ] ir) (Some(Json.Bool true)) "command"
                Expect.equal (at [ "budget"; "usd" ] ir) (Some(Json.int 15)) "budget"

                Expect.equal
                    (at [ "inputs"; "runId"; "type" ] ir)
                    (Some(Json.String "string"))
                    "an input's type from Expr<string>"

                Expect.equal
                    (at [ "inputs"; "runId"; "description" ] ir)
                    (Some(Json.String "The failing run"))
                    "its doc"

                Expect.equal (at [ "inputs"; "strict"; "default" ] ir) (Some(Json.Bool false)) "a default"
                Expect.equal (at [ "inputs"; "tries"; "type" ] ir) (Some(Json.String "integer")) "integer"

                Expect.equal
                    (at [ "nodes"; "logs"; "run" ] ir)
                    (Some(Json.String "gh run view ${{ inputs.runId }} --log-failed"))
                    "a typed reference in an interpolated string is a template"

                Expect.equal
                    (at [ "nodes"; "fix"; "goal"; "protect" ] ir)
                    (Some(Json.Array [ Json.String "tests/**" ]))
                    "protect"

                Expect.equal
                    (at [ "nodes"; "review"; "input"; "diff" ] ir)
                    (Some(Json.String "${{ fix.diff }}"))
                    "a typed input"

                Expect.equal
                    (at [ "nodes"; "report"; "when" ] ir)
                    (Some(Json.String "((review.verdict != 'approve') || inputs.strict)"))
                    "a condition"

                Expect.equal (at [ "result"; "verdict" ] ir) (Some(Json.String "${{ review.verdict }}")) "the result"

                let plan = valid fixCi

                Expect.equal
                    plan.Waves
                    [ [ "logs" ]; [ "fix" ]; [ "review" ]; [ "report" ] ]
                    "edges from the references"
            }

            test "fan-out over a typed list with typed items, loops, subs, extension nodes, resumes" {
                let parallel' =
                    workflow "implement-parallel" {
                        let! plan =
                            agent<Plan>
                                "plan"
                                "planner"
                                {|
                                    goal = "split it"
                                    constraints = []
                                |}

                        let! impl =
                            fanOut "impl" plan.Steps (fun item index ->
                                steps {
                                    let! work = agent<TaskResult> "work" "implementer" $"Step {index}: {item.Title}"
                                    return work.Summary
                                })
                            |> isolated "lane"

                        let! again =
                            agent<TaskResult> "again" "implementer" $"Tidy {View.item 0 impl}"
                            |> resuming "plan"

                        let! tries =
                            loop
                                "tries"
                                3
                                (fun iteration (previous: RunValue) ->
                                    steps {
                                        let! attempt = run "attempt" $"make || echo {previous.Output} {iteration}"
                                        return attempt
                                    })
                                (fun result -> result.ExitCode ==. lit 0)

                        let! greeted = sub<AnyValue> "greeted" "greet" {| who = again.Summary |}
                        let! loud = node<Shout> "loud" "shout" {| text = tries.Stdout |}

                        return
                            {|
                                loud = loud.Loud
                                greeted = greeted.Value
                            |}
                    }

                let ir = parse parallel'

                Expect.equal
                    (at [ "nodes"; "impl"; "fanOut"; "items" ] ir)
                    (Some(Json.String "${{ plan.steps }}"))
                    "items"

                Expect.equal
                    (at [ "nodes"; "impl"; "fanOut"; "nodes"; "work"; "input" ] ir)
                    (Some(Json.String "Step ${{ index }}: ${{ item.title }}"))
                    "a typed item"

                Expect.equal
                    (at [ "nodes"; "impl"; "fanOut"; "result" ] ir)
                    (Some(Json.String "${{ work.summary }}"))
                    "its result"

                Expect.equal
                    (at [ "nodes"; "again"; "input" ] ir)
                    (Some(Json.String "Tidy ${{ impl[0] }}"))
                    "an item of a list"

                Expect.equal (at [ "nodes"; "again"; "context"; "resume" ] ir) (Some(Json.String "plan")) "resume"

                Expect.equal
                    (at [ "nodes"; "tries"; "loop"; "until" ] ir)
                    (Some(Json.String "(result.exitCode == 0)"))
                    "until"

                Expect.equal
                    (at [ "nodes"; "tries"; "loop"; "nodes"; "attempt"; "run" ] ir)
                    (Some(Json.String "make || echo ${{ previous.output }} ${{ iteration }}"))
                    "previous and iteration"

                Expect.equal
                    (at [ "nodes"; "greeted"; "sub"; "workflow" ] ir)
                    (Some(Json.String "greet"))
                    "a sub by name"

                Expect.equal (at [ "nodes"; "loud"; "node" ] ir) (Some(Json.String "shout")) "an extension node"
                Expect.equal (at [ "result"; "loud" ] ir) (Some(Json.String "${{ loud.loud }}")) "its typed value"
                Expect.equal (at [ "result"; "greeted" ] ir) (Some(Json.String "${{ greeted }}")) "an untyped value"
                valid parallel' |> ignore
            }

            test "two nodes with one id fail when the workflow is built; a unit result is every node's value" {
                Expect.throws
                    (fun () ->
                        workflow "twice" {
                            let! _ = run "a" "x"
                            let! _ = run "a" "y"
                            return ()
                        }
                        |> ignore)
                    "two ids"

                let w =
                    workflow "plain" {
                        let! a = run "a" "echo a"
                        let! _ = run "b" $"echo {a.Stdout}"
                        return ()
                    }

                Expect.isNone (at [ "result" ] (parse w)) "no result"
                valid w |> ignore
            }

            test "lem.workflow.fsharp carries the library's source" {
                let library =
                    System.IO.File.ReadAllText(
                        Lem.Kernel.Tests.Repo.path [ "src"; "Lem.Workflows.FSharp"; "Workflows.fs" ]
                    )

                Lem.Kernel.Tests.Repo.expectGenerated
                    [ "extensions"; "Lem.Ext.WorkflowFSharp"; "Library.fs" ]
                    ("// Generated from src/Lem.Workflows.FSharp/Workflows.fs by tests/Lem.Workflows.FSharp.Tests. Do not edit:\n// rerun the tests with UPDATE_GOLDEN=1.\n/// The F# workflows library's source, which lem writes beside `.fsx` workflows as `lem.fsx`.\nmodule Lem.Ext.WorkflowFSharp.Library\n\n[<Literal>]\nlet Source =\n    \"\"\""
                     + library
                     + "\"\"\"\n")
            }

            test "the format reads dotnet fsi's output: workflows by their marker, errors with their lines" {
                let output =
                    "noise\nLEM-WORKFLOW {\"name\":\"a\",\"nodes\":{\"x\":{\"run\":\"y\"}}}\nLEM-WORKFLOW {\"name\":\"b\",\"nodes\":{}}\n"

                match Lem.Ext.WorkflowFSharp.WorkflowFSharp.workflowsOf output with
                | Ok [ a; b ] ->
                    Expect.equal (Json.tryField "name" a) (Some(Json.String "a")) "the first"
                    Expect.equal (Json.tryField "name" b) (Some(Json.String "b")) "the second"
                | other -> failtest $"{other}"

                let problems =
                    Lem.Ext.WorkflowFSharp.WorkflowFSharp.problemsOf
                        "/w/.lem/workflows/fix-ci.fsx"
                        "\n/w/.lem/workflows/fix-ci.fsx(12,9): error FS0039: The value or constructor 'nope' is not defined.\n/w/.lem/workflows/lem.fsx(3,1): error FS0010: Unexpected\n"

                Expect.equal
                    problems
                    [
                        "line 12: FS0039: The value or constructor 'nope' is not defined."
                        "lem.fsx line 3: FS0010: Unexpected"
                    ]
                    "errors with their lines"

                Expect.stringStarts
                    (Lem.Ext.WorkflowFSharp.WorkflowFSharp.problemsOf "/w/x.fsx" "Unhandled exception. boom\n").Head
                    "the script failed: "
                    "a script that throws"
            }

            test "agent<'Out> with your own record asks the agent for that type (T304e)" {
                let triage =
                    workflow "triage" {
                        let! c = agent<Classification> "classify" "implementer" "Classify the failure"
                        let! r = agent<Review> "review" "reviewer" {| diff = "x"; intent = "y" |}
                        let! _ = run "rerun" "gh run rerun" |> whenever (c.Kind ==. lit "flaky")

                        return
                            {|
                                files = c.Files
                                verdict = r.Verdict
                            |}
                    }

                let ir = parse triage

                Expect.equal
                    (at [ "nodes"; "classify"; "output"; "title" ] ir)
                    (Some(Json.String "Classification"))
                    "its name"

                Expect.equal
                    (at [ "nodes"; "classify"; "output"; "properties"; "confidence"; "type" ] ir)
                    (Some(Json.String "number"))
                    "fields typed from the record"

                Expect.equal
                    (at [ "nodes"; "classify"; "output"; "properties"; "files"; "items"; "type" ] ir)
                    (Some(Json.String "string"))
                    "lists"

                Expect.isNone (at [ "nodes"; "review"; "output" ] ir) "the agent's own type: nothing asked"
                let plan = valid triage
                Expect.equal plan.Dependencies["rerun"] [ "classify" ] "a typed condition"
            }

            test "approval and timer gates (T306a)" {
                let gated =
                    workflow "gated" {
                        let! pause = timer "pause" 60
                        let! ok = approval "ok" $"Ship after {pause.Until}?" (Some 3600)
                        let! _ = run "ship" "make ship" |> whenever (ok.Approved &&. Expr.not ok.TimedOut)
                        return ok.Reason
                    }

                let ir = parse gated
                Expect.equal (at [ "nodes"; "pause"; "wait"; "seconds" ] ir) (Some(Json.int 60)) "a timer"
                Expect.equal (at [ "nodes"; "ok"; "wait"; "timeout" ] ir) (Some(Json.int 3600)) "a timeout"

                Expect.equal
                    (at [ "nodes"; "ok"; "wait"; "approval" ] ir)
                    (Some(Json.String "Ship after ${{ pause.until }}?"))
                    "the question"

                let plan = valid gated
                Expect.equal plan.Dependencies["ship"] [ "ok" ] "typed"
            }
        ]
