/// The workflow IR (spec §8.3, §8.4): parsing, expressions and templates, and load-time validation
/// (the graph, references, typed edges) with the waves nodes run in.
module Fx.Workflows.Tests.WorkflowTests

open Expecto
open Fx.Contracts
open Fx.Workflows

let private ok (result: Result<'T, 'E>) : 'T =
    match result with
    | Ok value -> value
    | Error e -> failtest $"{e}"

let private json (text: string) : Json = Json.parse text |> ok

let private str (fields: string list) : Schema =
    {
        Kind =
            SchemaKind.Named
                {
                    Name = "Review"
                    Body =
                        {
                            Kind =
                                SchemaKind.Object
                                    {
                                        Fields =
                                            fields
                                            |> List.map (fun f ->
                                                {
                                                    Name = f
                                                    Schema =
                                                        {
                                                            Kind = SchemaKind.Any
                                                            Description = None
                                                        }
                                                    Presence = Presence.Required
                                                })
                                        UnknownFields = UnknownFields.Ignore
                                    }
                            Description = None
                        }
                }
        Description = None
    }

let private catalogs: Catalogs =
    {
        AgentExists = fun name -> List.contains name [ "implementer"; "reviewer"; "explorer" ]
        AgentOutput =
            fun name ->
                match name with
                | "reviewer" -> Some(str [ "verdict"; "summary"; "findings" ])
                | _ -> None
    }

let private validate (text: string) = Validate.json catalogs (json text)

let private problems (text: string) : string list =
    match validate text with
    | Ok plan -> failtest $"expected problems, got {plan}"
    | Error problems -> problems

let private fixCi =
    """{
  "name": "fix-ci",
  "inputs": { "run_id": "string", "strict": { "type": "boolean", "default": false } },
  "budget": { "usd": 15 },
  "instructions": "Never weaken tests.",
  "nodes": {
    "logs": { "run": "gh run view ${{ inputs.run_id }} --log-failed" },
    "fix": { "goal": { "objective": "CI passes", "verify": [{ "kind": "command", "name": "test", "run": "dotnet test" }] }, "needs": "logs" },
    "review": { "agent": "reviewer", "input": { "diff": "${{ fix.diff }}", "intent": "fix CI" } },
    "report": { "run": "echo ${{ review.verdict }}", "when": "review.verdict != 'approve' || inputs.strict" }
  },
  "result": { "verdict": "${{ review.verdict }}", "log": "exit ${{ logs.exitCode }}" }
}"""

[<Tests>]
let tests =
    testList
        "workflows"
        [
            testList
                "expressions"
                [
                    test "paths, literals, comparisons and logic" {
                        let scope =
                            Map.ofList
                                [
                                    "inputs", json """{"n": 3, "name": "x"}"""
                                    "review", json """{"verdict": "approve", "findings": [{"file": "a.fs"}]}"""
                                ]

                        let eval text = Expr.eval scope (Expr.parse text |> ok)
                        Expect.equal (eval "review.verdict == 'approve'") (Json.Bool true) "equal"
                        Expect.equal (eval "review.findings[0].file") (Json.String "a.fs") "index"
                        Expect.equal (eval "review.missing.deeper") Json.Null "missing is null"
                        Expect.equal (eval "inputs.n >= 3 && !(inputs.name == \"y\")") (Json.Bool true) "logic"
                        Expect.equal (eval "inputs.n < 2 || false") (Json.Bool false) "or"
                        Expect.equal (eval "inputs.n == 3.0") (Json.Bool true) "numbers compare by value"
                        Expect.isError (Expr.parse "a ==") "incomplete"
                        Expect.isError (Expr.parse "a b") "trailing"
                        Expect.isError (Expr.parse "'open") "unclosed"
                    }

                    test "templates: a lone hole keeps its value; text makes a string" {
                        let scope = Map.ofList [ "logs", json """{"exitCode": 1, "output": "boom"}""" ]

                        let render text =
                            Expr.render scope (Expr.template text |> ok)

                        Expect.equal (render "${{ logs.exitCode }}") (Json.int 1) "a number stays a number"

                        Expect.equal
                            (render "code ${{ logs.exitCode }}: ${{logs.output}}")
                            (Json.String "code 1: boom")
                            "text"

                        Expect.equal (render "none: ${{ logs.nothing }}.") (Json.String "none: .") "null is nothing"

                        Expect.equal
                            (Expr.interpolate scope (json """{"a": ["${{ logs.output }}"], "b": 2}"""))
                            (json """{"a": ["boom"], "b": 2}""")
                            "inside JSON"

                        Expect.isError (Expr.template "${{ open") "unclosed hole"
                    }
                ]

            test "a workflow reads and validates; waves follow its references" {
                let plan = validate fixCi |> ok
                Expect.equal plan.Workflow.Name "fix-ci" "name"
                Expect.equal plan.Workflow.Inputs.Length 2 "inputs"
                Expect.equal plan.Workflow.Budget.Usd (Some 15m) "budget"
                Expect.equal plan.Dependencies["review"] [ "fix" ] "a reference is an edge"
                Expect.equal plan.Dependencies["fix"] [ "logs" ] "needs"
                Expect.equal plan.Waves [ [ "logs" ]; [ "fix" ]; [ "review" ]; [ "report" ] ] "waves"

                let side =
                    validate
                        """{"name":"p","nodes":{"a":{"run":"a"},"b":{"run":"b"},"c":{"run":"${{ a.output }} ${{ b.output }}"}}}"""
                    |> ok

                Expect.equal side.Waves [ [ "a"; "b" ]; [ "c" ] ] "independent nodes share a wave"
            }

            test "typed edges: paths into nodes' values and inputs are checked" {
                let ps =
                    problems
                        """{"name":"t","inputs":{"n":"number"},"nodes":{
                          "logs":{"run":"x"},
                          "review":{"agent":"reviewer","input":{"diff":"${{ logs.stdoutt }}","intent":"${{ inputs.n.x }}"}},
                          "next":{"run":"${{ review.kind }} ${{ inputs.m }}"}}}"""

                Expect.exists ps (fun p -> p.Contains "logs.stdoutt" && p.Contains "has no field stdoutt") "run's value"

                Expect.exists
                    ps
                    (fun p -> p.Contains "review.kind" && p.Contains "Review has no field kind")
                    "agent's type"

                Expect.exists
                    ps
                    (fun p -> p.Contains "inputs.n" && p.Contains "a number has no field x")
                    "an input's type"

                Expect.exists ps (fun p -> p.Contains "inputs.m is not an input") "undeclared input"
            }

            test "graph problems: unknown nodes, cycles, self references, bad resumes" {
                let ps =
                    problems
                        """{"name":"g","nodes":{
                          "a":{"run":"${{ b.output }}"},
                          "b":{"run":"${{ a.output }}"},
                          "c":{"run":"x","needs":["zz"]},
                          "d":{"run":"${{ d.output }}"},
                          "e":{"agent":"implementer","context":{"resume":"c"}},
                          "f":{"agent":"nobody"}}}"""

                Expect.exists ps (fun p -> p.Contains "a cycle among a, b") "cycle"
                Expect.exists ps (fun p -> p.Contains "unknown node zz") "unknown need"
                Expect.exists ps (fun p -> p.Contains "cannot read its own value") "self"
                Expect.exists ps (fun p -> p.Contains "resume names an earlier agent node") "resume"
                Expect.exists ps (fun p -> p.Contains "no agent nobody") "agent"
            }

            test "kinds and members of later tasks are refused, naming the task" {
                let ps =
                    problems
                        """{"name":"l","on":{"manual":{}},"outputs":{"create-pull-request":{}},"nodes":{
                          "w":{"wait":{"approval":"ok?"}},
                          "l":{"loop":{}},
                          "pr":{"output":"create-pull-request"},
                          "c":{"agent":"explorer","output":"FailureKind"},
                          "e":{"run":"x","env":"cloud"}}}"""

                for task in [ "T404"; "T405"; "T306a"; "T304b"; "T304e"; "T304d" ] do
                    Expect.exists ps (fun p -> p.Contains task) task
            }

            test "malformed nodes and workflows say where" {
                let ps =
                    problems
                        """{"nodes":{"a":{"run":"x","agent":"y"},"b":{},"c":{"run":"x","retry":99},"d":{"goal":"tests pass"},"bad id":{"run":"x"}}}"""

                Expect.exists ps (fun p -> p.StartsWith "name:") "name"
                Expect.exists ps (fun p -> p.Contains "nodes.a: names several kinds") "two kinds"
                Expect.exists ps (fun p -> p.Contains "nodes.b: names no kind") "no kind"
                Expect.exists ps (fun p -> p.Contains "nodes.c.retry") "retry"
                Expect.exists ps (fun p -> p.Contains "nodes.d.goal: a goal object") "goal"
                Expect.exists ps (fun p -> p.Contains "nodes.bad id") "id"

                Expect.exists
                    (problems """{"name":"x","nodes":{"g":{"goal":{"objective":"o","verify":[]}}}}""")
                    (fun p -> p.Contains "nodes.g.goal" && p.Contains "at least one check")
                    "the goal's own validation"
            }

            test "inputs: defaults, types, unknown and required" {
                let workflow = Ir.parse (json fixCi) |> ok

                Expect.equal
                    (Ir.inputs workflow (json """{"run_id": "42"}"""))
                    (Ok(json """{"run_id": "42", "strict": false}"""))
                    "default filled"

                match Ir.inputs workflow (json """{"run_id": 42, "other": 1}""") with
                | Error ps ->
                    Expect.exists ps (fun p -> p.Contains "inputs.run_id: a string") "type"
                    Expect.exists ps (fun p -> p.Contains "inputs.other") "unknown"
                | Ok _ -> failtest "accepted"

                Expect.isError (Ir.inputs workflow (json "{}")) "required"
            }
        ]
