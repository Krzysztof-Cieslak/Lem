/// The workflow IR (spec §8.3, §8.4): parsing, expressions and templates, and load-time validation
/// (the graph, references, typed edges) with the waves nodes run in.
module Lem.Workflows.Tests.WorkflowTests

open Expecto
open Lem.Contracts
open Lem.Workflows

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

/// An extension's node kind, as validation sees it: `shout`, settings `{text}` and output `{loud}`.
let private extNodes (name: string) : ExtNodeInfo option =
    match name with
    | "shout"
    | "tests.workflows/shout" ->
        Some
            {
                Settings =
                    Some(
                        Json.parse
                            """{"type":"object","properties":{"text":{"type":"string"},"times":{"type":"integer"}},"required":["text"],"additionalProperties":false}"""
                        |> Result.defaultValue Json.Null
                    )
                Output =
                    Some(
                        Json.parse
                            """{"type":"object","properties":{"loud":{"type":"string"},"parts":{"type":"array","items":{"type":"string"}}},"required":["loud"]}"""
                        |> Result.defaultValue Json.Null
                    )
            }
    | _ -> None

let private catalogs: Catalogs =
    {
        AgentExists = fun name -> List.contains name [ "implementer"; "reviewer"; "explorer" ]
        CopyProviderExists = fun name -> List.contains name [ "worktree"; "acme.copies/lane" ]
        WorkflowNamed = fun _ -> None
        EnvExists = fun name -> List.contains name [ "box"; "far" ]
        OutputKind = fun name -> if name = "nope" then None else Some(Json.Object [])
        ExtNode = extNodes
        // A fake format's runtime serves fsharp (T407da).
        ScriptLanguage = fun language -> List.contains language [ "typescript"; "fsharp" ]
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
                          "l":{"loop":{}},
                          "pr":{"output":"create-pull-request"},
                          "e":{"run":"x"}}}"""

                for task in [ "T404"; "T405" ] do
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

            test "fanOut: items from a list decided at run time, item typed from the list, outer reads as edges" {
                let catalogs: Catalogs =
                    {
                        AgentExists = fun _ -> true
                        CopyProviderExists = fun name -> List.contains name [ "worktree"; "acme.copies/lane" ]
                        WorkflowNamed = fun _ -> None
                        OutputKind = fun name -> if name = "nope" then None else Some(Json.Object [])
                        EnvExists = fun name -> List.contains name [ "box"; "far" ]
                        ExtNode = extNodes
                        ScriptLanguage = fun _ -> true
                        AgentOutput =
                            fun name ->
                                match name with
                                | "planner" ->
                                    let stepSchema = str [ "description"; "check" ]

                                    Some
                                        {
                                            Kind =
                                                SchemaKind.Object
                                                    {
                                                        Fields =
                                                            [
                                                                {
                                                                    Name = "steps"
                                                                    Schema =
                                                                        {
                                                                            Kind =
                                                                                SchemaKind.Array
                                                                                    {
                                                                                        Items = stepSchema
                                                                                        MinItems = None
                                                                                        MaxItems = None
                                                                                    }
                                                                            Description = None
                                                                        }
                                                                    Presence = Presence.Required
                                                                }
                                                            ]
                                                        UnknownFields = UnknownFields.Ignore
                                                    }
                                            Description = None
                                        }
                                | _ -> None
                    }

                let plan =
                    Validate.json
                        catalogs
                        (json
                            """{"name":"par","nodes":{
                              "plan":{"agent":"planner","input":"split it"},
                              "ctx":{"run":"git log -1"},
                              "impl":{"fanOut":{"items":"${{ plan.steps }}","concurrency":2,"join":"all",
                                "node":{"agent":"implementer","input":"${{ index }}: ${{ item.description }} after ${{ ctx.output }}"}}},
                              "review":{"agent":"reviewer","input":{"diff":"${{ impl[0].summary }}","intent":"x"}}}}""")
                    |> ok

                Expect.equal plan.Dependencies["impl"] [ "plan"; "ctx" ] "items and the body's outer read are edges"
                Expect.equal plan.Waves [ [ "plan"; "ctx" ]; [ "impl" ]; [ "review" ] ] "waves"

                match plan.Workflow.Nodes[2].Kind with
                | NodeKind.FanOut f ->
                    Expect.equal f.Concurrency 2 "concurrency"
                    Expect.equal f.Join Join.All "join"
                    Expect.equal f.MaxItems 50 "maxItems default"
                | other -> failtest $"{other}"

                let typed =
                    match
                        Validate.json
                            catalogs
                            (json
                                """{"name":"par","nodes":{
                                  "plan":{"agent":"planner","input":"split it"},
                                  "impl":{"fanOut":{"items":"${{ plan.steps }}","node":{"run":"echo ${{ item.title }}"}}},
                                  "bad":{"fanOut":{"items":"${{ plan }}","node":{"run":"echo"}}},
                                  "self":{"fanOut":{"items":"${{ plan.steps }}","node":{"run":"${{ self }}"}}}}}""")
                    with
                    | Error ps -> ps
                    | Ok _ -> failtest "accepted"

                Expect.exists
                    typed
                    (fun p -> p.Contains "item.title" && p.Contains "Review has no field title")
                    "the item's type"

                Expect.exists
                    typed
                    (fun p -> p.Contains "nodes.bad.fanOut.items" && p.Contains "not a list")
                    "not a list"

                Expect.exists
                    typed
                    (fun p -> p.Contains "nodes.self.fanOut." && p.Contains "unknown name self")
                    "a body cannot read its own node"
            }

            test "fanOut and loop bodies: nodes and a result; loop's until sees result; limits" {
                let plan =
                    validate
                        """{"name":"l","inputs":{"tasks":"array"},"nodes":{
                          "fan":{"fanOut":{"items":"${{ inputs.tasks }}","join":{"atLeast":1},"maxItems":5,
                            "nodes":{"a":{"run":"echo ${{ item }}"},"b":{"run":"echo ${{ a.output }}"}},"result":"${{ b.stdout }}"}},
                          "fix":{"loop":{"max":3,"until":"result.exitCode == 0 || iteration >= 2",
                            "node":{"run":"make || echo ${{ previous.output }}"}}}}}"""
                    |> ok

                Expect.equal plan.Waves [ [ "fan"; "fix" ] ] "one wave"

                let ps =
                    problems
                        """{"name":"l","nodes":{
                          "a":{"loop":{"until":"result.nope","node":{"run":"x"}}},
                          "b":{"fanOut":{"items":"${{ a }}","join":{"atLeast":9},"maxItems":3,"node":{"run":"x"}}},
                          "c":{"run":"x"}}}"""

                let parsing =
                    problems
                        """{"name":"l","nodes":{
                          "c":{"fanOut":{"items":"x","nodes":{"item":{"run":"x"}}}},
                          "d":{"loop":{"node":{"run":"x"}}}}}"""

                Expect.exists ps (fun p -> p.Contains "loop.until" && p.Contains "result.nope") "until's typed result"
                Expect.exists ps (fun p -> p.Contains "at least 9 of at most 3") "an impossible join"
                Expect.exists parsing (fun p -> p.Contains "cannot be named item") "reserved names"
                Expect.exists parsing (fun p -> p.Contains "nodes.d.loop.until") "until is required"
            }

            test "sub: an inline workflow checked with its inputs" {
                let plan =
                    validate
                        """{"name":"outer","nodes":{
                          "pre":{"run":"echo hi"},
                          "inner":{"sub":{"workflow":{"name":"inner","inputs":{"msg":"string"},"nodes":{"say":{"run":"echo ${{ inputs.msg }}"}},"result":"${{ say.stdout }}"},
                                            "inputs":{"msg":"${{ pre.stdout }}"}}}}}"""
                    |> ok

                Expect.equal plan.Dependencies["inner"] [ "pre" ] "inputs read outer nodes"

                let ps =
                    problems
                        """{"name":"outer","nodes":{
                          "inner":{"sub":{"workflow":{"name":"inner","inputs":{"msg":"string"},"nodes":{"say":{"run":"echo ${{ nope.x }}"}}},
                                            "inputs":{"other":1}}}}}"""

                let named =
                    problems """{"name":"outer","nodes":{"named":{"sub":{"workflow":"fix-ci"}}}}"""

                Expect.exists
                    ps
                    (fun p ->
                        p.Contains "nodes.inner.sub.workflow.nodes.say"
                        && p.Contains "unknown name nope")
                    "inner problems"

                Expect.exists ps (fun p -> p.Contains "sub.inputs.other") "unknown input"
                Expect.exists ps (fun p -> p.Contains "sub.inputs.msg: required") "required input"

                Expect.exists
                    named
                    (fun p -> p.Contains "no workflow fix-ci in the catalog")
                    "a name not in the catalog"
            }

            test "isolation: a workspace-copy provider per node or fan-out item, its settings, a resolver, merge or not" {
                let plan =
                    validate
                        """{"name":"iso","inputs":{"items":"array"},"nodes":{
                          "a":{"run":"x","isolation":"worktree"},
                          "b":{"isolation":{"provider":"acme.copies/lane","settings":{"base":"main"},"resolver":"implementer","merge":"none"},
                               "fanOut":{"items":"${{ inputs.items }}","node":{"run":"y"}}}}}"""
                    |> ok

                Expect.equal
                    plan.Workflow.Nodes[0].Isolation
                    (Some
                        {
                            Provider = "worktree"
                            Settings = Json.Null
                            Resolver = None
                            Merge = true
                        })
                    "a provider's name"

                Expect.equal
                    plan.Workflow.Nodes[1].Isolation
                    (Some
                        {
                            Provider = "acme.copies/lane"
                            Settings = json """{"base":"main"}"""
                            Resolver = Some "implementer"
                            Merge = false
                        })
                    "an extension's provider, settings, a resolver, no merge"

                let ps =
                    problems
                        """{"name":"iso","nodes":{
                          "a":{"run":"x","isolation":{"settings":{}}},
                          "b":{"run":"x","isolation":{"provider":"worktree","merge":"later"}},
                          "c":{"fanOut":{"items":"x","nodes":{"merge":{"run":"x"}}}}}}"""

                Expect.exists ps (fun p -> p.Contains "nodes.a.isolation.provider") "a provider is needed"
                Expect.exists ps (fun p -> p.Contains "nodes.b.isolation.merge") "apply or none"
                Expect.exists ps (fun p -> p.Contains "cannot be named merge") "an item's own step names are reserved"

                let unknown =
                    problems
                        """{"name":"iso","nodes":{
                          "a":{"run":"x","isolation":"docker"},
                          "b":{"run":"x","isolation":{"provider":"worktree","resolver":"nobody"}}}}"""

                Expect.exists unknown (fun p -> p.Contains "no workspace-copy provider docker") "the provider exists"
                Expect.exists unknown (fun p -> p.Contains "isolation.resolver: no agent nobody") "the resolver exists"
            }

            test "the catalog: files by format, the project's over the host's, issues, subs by name inlined" {
                let file (origin: WorkflowOrigin) (path: string) (text: string) : WorkflowFile =
                    {
                        Origin = origin
                        Path = path
                        Text = text
                    }

                let catalog =
                    WorkflowCatalog.build
                        [ WorkflowCatalog.json ]
                        [
                            file
                                WorkflowOrigin.Host
                                "h/hello.json"
                                """{"name":"hello","description":"host's","nodes":{"a":{"run":"echo host"}}}"""
                            file WorkflowOrigin.Host "h/twice.json" """{"name":"hello","nodes":{"a":{"run":"x"}}}"""
                            file WorkflowOrigin.Host "h/notes.txt" "not a workflow"
                            file WorkflowOrigin.Host "h/broken.json" """{"name":"broken"""
                            file
                                WorkflowOrigin.Project
                                "p/hello.json"
                                """{"name":"hello","description":"project's","command":true,"inputs":{"who":"string"},"nodes":{"a":{"run":"echo ${{ inputs.who }}"}}}"""
                            file
                                WorkflowOrigin.Project
                                "p/outer.json"
                                """{"name":"outer","nodes":{"b":{"sub":{"workflow":"hello","inputs":{"who":"x"}}}}}"""
                            file
                                WorkflowOrigin.Project
                                "p/loop.json"
                                """{"name":"loop","nodes":{"b":{"sub":{"workflow":"loop"}}}}"""
                        ]

                Expect.equal (catalog.Entries |> List.map _.Name) [ "hello"; "loop"; "outer" ] "by name"
                let hello = (WorkflowCatalog.tryFind "hello" catalog).Value
                Expect.equal hello.Description (Some "project's") "the project's replaces the host's"
                Expect.isTrue hello.Command "command"
                Expect.equal (hello.Inputs |> List.map _.Name) [ "who" ] "inputs"

                Expect.exists
                    catalog.Issues
                    (fun (path, m) -> path = "h/twice.json" && m.Contains "another workflow is named hello")
                    "twice in one place"

                Expect.exists catalog.Issues (fun (path, _) -> path = "h/broken.json") "a file that does not read"

                Expect.isFalse
                    (catalog.Issues |> List.exists (fun (path, _) -> path = "h/notes.txt"))
                    "other files are not workflows"

                match WorkflowCatalog.inlineSubs catalog (WorkflowCatalog.tryFind "outer" catalog).Value.Workflow with
                | Ok inlined ->
                    let sub =
                        Json.tryField "nodes" inlined
                        |> Option.bind (Json.tryField "b")
                        |> Option.bind (Json.tryField "sub")

                    Expect.equal
                        (sub
                         |> Option.bind (Json.tryField "workflow")
                         |> Option.bind (Json.tryField "name"))
                        (Some(Json.String "hello"))
                        "the named workflow is inlined"

                    Expect.isOk (Validate.json catalogs inlined) "and validates"
                | Error e -> failtest $"{e}"

                match WorkflowCatalog.inlineSubs catalog (WorkflowCatalog.tryFind "loop" catalog).Value.Workflow with
                | Error problems -> Expect.exists problems (fun p -> p.Contains "cycle") "a cycle"
                | Ok _ -> failtest "a cycle was inlined"

                match
                    WorkflowCatalog.inlineSubs
                        catalog
                        (json """{"name":"x","nodes":{"b":{"sub":{"workflow":"nope"}}}}""")
                with
                | Error problems -> Expect.exists problems (fun p -> p.Contains "no workflow nope") "unknown"
                | Ok _ -> failtest "an unknown name was inlined"

                // Validation sees named workflows through the catalogs.
                let named =
                    { catalogs with
                        WorkflowNamed = fun n -> WorkflowCatalog.tryFind n catalog |> Option.map _.Workflow
                    }

                Expect.isOk
                    (Validate.json
                        named
                        (json """{"name":"y","nodes":{"b":{"sub":{"workflow":"hello","inputs":{"who":"z"}}}}}"""))
                    "by name"

                Expect.exists
                    (match Validate.json named (json """{"name":"y","nodes":{"b":{"sub":{"workflow":"hello"}}}}""") with
                     | Error ps -> ps
                     | Ok _ -> [])
                    (fun p -> p.Contains "sub.inputs.who: required")
                    "its inputs are checked"
            }

            test "extension nodes: settings checked against their schema, typed edges into their output" {
                let plan =
                    validate
                        """{"name":"x","inputs":{"who":"string"},"nodes":{
                          "a":{"node":"shout","settings":{"text":"hi ${{ inputs.who }}","times":2}},
                          "b":{"run":"echo ${{ a.loud }} ${{ a.parts[0] }}"}}}"""
                    |> ok

                Expect.equal plan.Dependencies["b"] [ "a" ] "an edge"

                match plan.Workflow.Nodes[0].Kind with
                | NodeKind.Ext(kind, settings) ->
                    Expect.equal kind "shout" "the kind"
                    Expect.equal (Json.tryField "times" settings) (Some(Json.int 2)) "settings"
                | other -> failtest $"{other}"

                let ps =
                    problems
                        """{"name":"x","nodes":{
                          "a":{"node":"shout","settings":{"times":"two","volume":3}},
                          "b":{"run":"echo ${{ a.quiet }}"},
                          "c":{"node":"whisper"}}}"""

                Expect.exists ps (fun p -> p.Contains "nodes.a.settings.text: required") "a required setting"
                Expect.exists ps (fun p -> p.Contains "nodes.a.settings.times: integer") "a setting's type"
                Expect.exists ps (fun p -> p.Contains "nodes.a.settings.volume: not a setting") "an unknown setting"
                Expect.exists ps (fun p -> p.Contains "a.quiet" && p.Contains "no field quiet") "the output's type"
                Expect.exists ps (fun p -> p.Contains "no extension node kind whisper") "an unknown kind"

                Expect.exists
                    (problems """{"name":"x","nodes":{"a":{"run":"x","settings":{}}}}""")
                    (fun p -> p.Contains "only extension nodes (node) take settings")
                    "settings belong to node"
            }


            test
                "script nodes in another language: a function of a script, typed; a language no runtime serves (T407da)" {
                let digest = "sha256:" + String.replicate 64 "a"

                let plan =
                    validate (
                        """{"name":"x","nodes":{
                          "logs":{"run":"printf 'a\nb'"},
                          "parse":{"script":{"language":"fsharp","code":"parse","input":{"type":"string"},"source":{"path":"/w/build.fsx","digest":"DIGEST"}},"input":"${{ logs.stdout }}","output":{"type":"integer"}},
                          "report":{"run":"echo ${{ parse }}","when":"parse > 1"}}}"""
                            .Replace("DIGEST", digest)
                    )
                    |> ok

                Expect.equal plan.Dependencies["parse"] [ "logs" ] "its input reads logs"

                match (plan.Node "parse").Kind with
                | NodeKind.Script s ->
                    Expect.equal s.Language "fsharp" "the language"
                    Expect.equal s.Code "parse" "the function"

                    Expect.equal
                        s.Source
                        (Some
                            {
                                Path = "/w/build.fsx"
                                Digest = digest
                            })
                        "its script"

                    Expect.isSome s.InputType "the input's type"
                | other -> failtest $"{other}"

                Expect.equal
                    (plan.Node "parse").Output
                    (Some("parseOutput", json """{"type":"integer"}"""))
                    "the output type"

                let fsharp (members: string) (rest: string) =
                    problems (
                        """{"name":"x","nodes":{"logs":{"run":"true"},"a":{"script":{"language":"fsharp","code":"parse",MEMBERS}REST}}}"""
                            .Replace("MEMBERS", members)
                            .Replace("REST", rest)
                    )

                let source = $""""source":{{"path":"/w/build.fsx","digest":"{digest}"}}"""

                // Typed: its input against its input type, paths into its value against its output type.
                Expect.exists
                    (fsharp (source + ""","input":{"type":"string"}""") ""","input":"${{ logs.exitCode }}" """)
                    (fun p -> p.Contains "nodes.a.input: logs.exitCode is integer, not string")
                    "the input's type"

                Expect.exists
                    (problems (
                        """{"name":"x","nodes":{"a":{"script":{"language":"fsharp","code":"parse",SOURCE},"output":{"type":"integer"}},"b":{"run":"echo ${{ a.lines }}"}}}"""
                            .Replace("SOURCE", source)
                    ))
                    (fun p -> p.Contains "a.lines")
                    "the output's type"

                Expect.exists
                    (fsharp """"source":{"path":"/w/build.fsx","digest":"abc"}""" "")
                    (fun p -> p.Contains "nodes.a.script.source")
                    "a digest is sha256:<hex>"

                Expect.exists
                    (fsharp (source + ""","path":"x" """) "")
                    (fun p -> p.Contains "nodes.a.script: unknown member path")
                    "unknown members"

                // A language no runtime serves is a load problem.
                let ps =
                    problems (
                        """{"name":"x","nodes":{"a":{"script":{"language":"python","code":"parse",SOURCE}}}}"""
                            .Replace("SOURCE", source)
                    )

                Expect.exists
                    ps
                    (fun p -> p.Contains "nodes.a.script.language: no runtime serves python script nodes")
                    "no runtime"

                Expect.isFalse (ps |> List.exists (fun p -> p.Contains "T407d")) "no longer a later task"
            }

            test "script nodes: inline TypeScript, typed input and output, mistakes (T407c)" {
                let plan =
                    validate
                        """{"name":"x","nodes":{
                          "logs":{"run":"printf 'a\\nb'"},
                          "count":{"script":{"language":"typescript","code":"return input.split('\\n').length","input":{"type":"string"}},"input":"${{ logs.stdout }}","output":{"type":"integer"}},
                          "report":{"run":"echo ${{ count }}","when":"count > 1"}}}"""
                    |> ok

                Expect.equal plan.Dependencies["count"] [ "logs" ] "its input reads logs"
                Expect.equal plan.Dependencies["report"] [ "count" ] "report reads count"

                match (plan.Node "count").Kind with
                | NodeKind.Script s ->
                    Expect.equal s.Language "typescript" "the language"
                    Expect.equal s.Code "return input.split('\\n').length" "the code"
                    Expect.equal s.Input (Json.String "${{ logs.stdout }}") "the input"
                    Expect.isSome s.InputType "the input's type"
                | other -> failtest $"{other}"

                Expect.equal
                    (plan.Node "count").Output
                    (Some("countOutput", json """{"type":"integer"}"""))
                    "the output type"

                let ps =
                    problems
                        """{"name":"x","nodes":{
                          "count":{"script":{"language":"typescript","code":"return 1"},"output":{"type":"integer"}},
                          "b":{"run":"echo ${{ count.lines }}"}}}"""

                Expect.exists ps (fun p -> p.Contains "count.lines") "an integer has no fields"

                Expect.exists
                    (problems
                        """{"name":"x","nodes":{"a":{"script":{"language":"typescript","code":"return input","input":{"type":"integer"}},"input":"three"}}}""")
                    (fun p -> p.Contains "nodes.a.input: integer")
                    "a literal input of the wrong type"

                Expect.exists
                    (problems """{"name":"x","nodes":{"a":{"script":{"language":"typescript"}}}}""")
                    (fun p -> p.Contains "nodes.a.script.code")
                    "missing code"

                Expect.exists
                    (problems
                        """{"name":"x","nodes":{"a":{"script":{"language":"typescript","code":"return 1"},"isolation":"worktree"}}}""")
                    (fun p -> p.Contains "nodes.a.isolation")
                    "no isolation"

                Expect.exists
                    (problems
                        """{"name":"x","nodes":{"a":{"script":{"language":"typescript","code":"return 1"},"context":"fresh"}}}""")
                    (fun p -> p.Contains "nodes.a.context")
                    "no context"

                Expect.exists
                    (problems """{"name":"x","nodes":{"a":{"script":{"language":"fsharp","code":"1"}}}}""")
                    (fun p -> p.Contains "nodes.a.script.source")
                    "another language names its script"

                Expect.exists
                    (problems
                        """{"name":"x","nodes":{"a":{"script":{"language":"typescript","code":"1","path":"a.ts"}}}}""")
                    (fun p -> p.Contains "nodes.a.script: unknown member path")
                    "no file-backed shape yet"

                // A whole template's type is checked against the input's at load.
                let mistyped =
                    problems
                        """{"name":"x","inputs":{"n":"integer"},"nodes":{
                          "logs":{"run":"true"},
                          "a":{"script":{"language":"typescript","code":"return 1","input":{"type":"string"}},"input":"${{ logs.exitCode }}"},
                          "b":{"script":{"language":"typescript","code":"return 1","input":{"type":"string"}},"input":"${{ inputs.n }}"}}}"""

                Expect.exists
                    mistyped
                    (fun p -> p.Contains "nodes.a.input: logs.exitCode is integer, not string")
                    "a node's value"

                Expect.exists mistyped (fun p -> p.Contains "nodes.b.input: inputs.n is integer, not string") "an input"

                Expect.isOk
                    (validate
                        """{"name":"x","nodes":{
                          "logs":{"run":"true"},
                          "a":{"script":{"language":"typescript","code":"return input","input":{"type":"number"}},"input":"${{ logs.exitCode }}"},
                          "b":{"script":{"language":"typescript","code":"return input","input":{"type":"string"}},"input":"${{ a }}"},
                          "c":{"script":{"language":"typescript","code":"return input","input":{"type":"string"}},"input":"code ${{ logs.exitCode }}"}}}""")
                    "an integer is a number; untyped values and text with a template are checked when they run"

                Expect.exists
                    (problems """{"name":"x","nodes":{"a":{"run":"x","input":1}}}""")
                    (fun p -> p.Contains "only agent and script nodes take an input")
                    "input belongs to agent and script"
            }
            test "JSON Schema (the subset nodes use): read for typed edges, values checked" {
                let s =
                    json
                        """{"type":"object","properties":{"n":{"type":"number"},"tags":{"type":"array","items":{"type":"string","enum":["a","b"]}}},"required":["n"]}"""

                Expect.isOk
                    (Validate.checkPath (JsonSchemaLite.read s) [ Segment.Field "tags"; Segment.Index 0 ])
                    "a path"

                Expect.isError (Validate.checkPath (JsonSchemaLite.read s) [ Segment.Field "nope" ]) "no such field"
                Expect.isEmpty (JsonSchemaLite.check "$" s (json """{"n":1,"tags":["a"]}""")) "a value that fits"

                Expect.equal
                    (JsonSchemaLite.check "$" s (json """{"n":"x","tags":["c"]}"""))
                    [ "$.n: number, not string \"x\""; "$.tags[0]: one of \"a\", \"b\"" ]
                    "problems"

                Expect.isEmpty (JsonSchemaLite.check "$" s (json """{"n":"${{ x.y }}"}""")) "templates are known later"
            }

            test "workflow types: an agent's output by a declared type or a schema, typed paths, unknown types" {
                let plan =
                    validate
                        """{"name":"triage",
                          "types":{"Classification":{"type":"object","properties":{"kind":{"type":"string","enum":["flaky","real"]},"files":{"type":"array","items":{"type":"string"}}},"required":["kind"]}},
                          "nodes":{
                            "classify":{"agent":"implementer","input":"Classify","output":"Classification"},
                            "rerun":{"run":"gh run rerun","when":"classify.kind == 'flaky'"},
                            "each":{"fanOut":{"items":"${{ classify.files }}","node":{"agent":"implementer","input":"x","output":"Classification"}}},
                            "inline":{"agent":"implementer","input":"y","output":{"title":"Score","type":"object","properties":{"score":{"type":"number"}}}},
                            "use":{"run":"echo ${{ inline.score }} ${{ each[0].kind }}"}}}"""
                    |> ok

                match plan.Workflow.Nodes |> List.tryFind (fun n -> n.Id = "classify") with
                | Some { Output = Some(name, schema) } ->
                    Expect.equal name "Classification" "the declared type"
                    Expect.isSome (Json.tryField "properties" schema) "resolved to its schema"
                | other -> failtest $"{other}"

                match plan.Workflow.Nodes |> List.tryFind (fun n -> n.Id = "inline") with
                | Some { Output = Some(name, _) } -> Expect.equal name "Score" "an inline schema's title"
                | other -> failtest $"{other}"

                Expect.equal plan.Dependencies["rerun"] [ "classify" ] "a typed condition is an edge"
                Expect.equal plan.Workflow.Types.Length 1 "its types"

                let ps =
                    problems
                        """{"name":"t","types":{"C":{"type":"object","properties":{"kind":{"type":"string"}}},"Bad":3},
                          "nodes":{
                            "a":{"agent":"implementer","input":"x","output":"C"},
                            "c":{"agent":"implementer","input":"x","output":"Nope"},
                            "d":{"agent":"implementer","input":"x","output":3}}}"""

                Expect.exists
                    (problems
                        """{"name":"t","types":{"C":{"type":"object","properties":{"kind":{"type":"string"}}}},
                          "nodes":{"a":{"agent":"implementer","input":"x","output":"C"},"b":{"run":"echo ${{ a.verdict }}"}}}""")
                    (fun p -> p.Contains "a.verdict")
                    "paths are checked against the declared type"

                Expect.exists ps (fun p -> p.Contains "nodes.c.output: no type Nope in types") "an unknown type"
                Expect.exists ps (fun p -> p.Contains "types.Bad: a JSON Schema") "a type that is not a schema"
                Expect.exists ps (fun p -> p.Contains "nodes.d.output") "output is a name or a schema"
            }

            test "environments: env names a spec of config, checked at load; bodies of fan-outs carry it" {
                let plan =
                    validate
                        """{"name":"e","inputs":{"xs":"array"},"nodes":{
                          "a":{"run":"make","env":"box"},
                          "b":{"env":"far","fanOut":{"items":"${{ inputs.xs }}","node":{"run":"echo ${{ item }}","env":"box"}}}}}"""
                    |> ok

                Expect.equal (plan.Workflow.Nodes |> List.map _.Env) [ Some "box"; Some "far" ] "by name"

                let ps =
                    problems """{"name":"e","nodes":{"a":{"run":"x","env":"cloud"},"b":{"run":"x","env":3}}}"""

                Expect.exists ps (fun p -> p.Contains "nodes.b.env: the name of an environment spec") "a name"

                let unknown = problems """{"name":"e","nodes":{"a":{"run":"x","env":"cloud"}}}"""
                Expect.exists unknown (fun p -> p.Contains "nodes.a.env: no environment spec cloud") "an unknown spec"
            }

            test "wait gates: approvals with a timeout, timers by seconds or until an instant, typed values, mistakes" {
                let plan =
                    validate
                        """{"name":"g","nodes":{
                          "pause":{"wait":{"seconds":30}},
                          "at":{"wait":{"until":"2026-12-01T09:00:00Z"}},
                          "ok":{"wait":{"approval":"Ship after ${{ pause.until }}?","timeout":3600}},
                          "ship":{"run":"echo","when":"ok.approved && !ok.timedOut"}}}"""
                    |> ok

                Expect.equal
                    (plan.Workflow.Nodes |> List.map (fun n -> n.Kind))
                    [
                        NodeKind.Wait(WaitGate.Timer(Some 30, None))
                        NodeKind.Wait(WaitGate.Timer(None, Some "2026-12-01T09:00:00Z"))
                        NodeKind.Wait(WaitGate.Approval("Ship after ${{ pause.until }}?", Some 3600))
                        NodeKind.Run "echo"
                    ]
                    "kinds"

                Expect.equal plan.Dependencies["ship"] [ "ok" ] "a typed edge"
                Expect.equal plan.Dependencies["ok"] [ "pause" ] "the question's reference"

                let ps =
                    problems
                        """{"name":"g","nodes":{
                          "a":{"wait":{"seconds":0}},
                          "b":{"wait":{"until":"tomorrow"}},
                          "c":{"wait":{"approval":"x","seconds":3}},
                          "d":{"wait":{"approval":"x","delay":3}}}}"""

                Expect.exists ps (fun p -> p.Contains "nodes.a.wait.seconds: whole seconds") "seconds"
                Expect.exists ps (fun p -> p.Contains "nodes.b.wait.until: an instant") "until"
                Expect.exists ps (fun p -> p.Contains "nodes.c.wait: one of") "one gate"
                Expect.exists ps (fun p -> p.Contains "nodes.d.wait.delay: unknown") "unknown members"

                Expect.exists
                    (problems
                        """{"name":"g","nodes":{"ok":{"wait":{"approval":"x"}},"b":{"run":"echo ${{ ok.verdict }}"}}}""")
                    (fun p -> p.Contains "ok.verdict")
                    "the approval's value is typed"
            }

            test "safe outputs: declared by kind (max, target, staged, approval); mistakes and unknown kinds" {
                let plan =
                    validate
                        """{"name":"o","outputs":{"create-pull-request":true,"add-comment":{"max":3,"target":"github.com/acme/app","staged":true,"approval":true}},
                          "nodes":{"a":{"run":"true"}}}"""
                    |> ok

                Expect.equal
                    plan.Workflow.Outputs
                    [
                        {
                            Kind = "create-pull-request"
                            Max = 1
                            Target = None
                            Staged = false
                            Approval = false
                        }
                        {
                            Kind = "add-comment"
                            Max = 3
                            Target = Some "github.com/acme/app"
                            Staged = true
                            Approval = true
                        }
                    ]
                    "the declarations"

                let ps =
                    problems
                        """{"name":"o","outputs":{"a":{"max":0},"b":{"stage":true},"c":3},"nodes":{"x":{"run":"true","output":"T"}}}"""

                Expect.exists ps (fun p -> p.Contains "outputs.a.max: from 1 to 50") "max"
                Expect.exists ps (fun p -> p.Contains "outputs.b.stage: unknown") "a typo"
                Expect.exists ps (fun p -> p.Contains "outputs.c: true, or") "a value"

                Expect.exists
                    ps
                    (fun p -> p.Contains "nodes.x.output: only agent and script nodes")
                    "output on a command"

                Expect.exists
                    (problems """{"name":"o","outputs":{"nope":true},"nodes":{"x":{"run":"true"}}}""")
                    (fun p -> p.Contains "outputs.nope: no safe-output kind nope")
                    "an unknown kind"
            }

            test "TypeScript workflow files: literal metadata, the file as the script; mistakes (T403)" {
                let file =
                    """// A workflow.
export const workflow = {
  name: 'fix-ci', // its name
  description: "Fixes CI",
  inputs: { runId: "string", attempts: { type: "integer", default: 3 }, },
  budget: { usd: 1.5 },
  /* a command of its own */ command: true,
}

export default async (lem, inputs) => {
  return await lem.run(`gh run view ${inputs.runId}`)
}
"""

                match TypeScriptFile.read file with
                | Ok ir ->
                    Expect.equal (Json.tryField "name" ir) (Some(Json.String "fix-ci")) "the name"
                    Expect.equal (Json.tryField "command" ir) (Some(Json.Bool true)) "a command"

                    Expect.equal
                        (Json.tryField "inputs" ir
                         |> Option.bind (Json.tryField "attempts")
                         |> Option.bind (Json.tryField "default"))
                        (Some(Json.int 3))
                        "nested literals"

                    Expect.equal
                        (Json.tryField "script" ir |> Option.bind (Json.tryField "code"))
                        (Some(Json.String file))
                        "the file is the script"

                    let plan = Validate.json catalogs ir |> ok
                    Expect.isSome plan.Workflow.Script "a script workflow"
                    Expect.isEmpty plan.Workflow.Nodes "no nodes"
                    Expect.equal (plan.Workflow.Inputs |> List.map _.Name) [ "runId"; "attempts" ] "its inputs"
                | Error e -> failtest $"{e}"

                let problem (text: string) =
                    match TypeScriptFile.read text with
                    | Ok _ -> failtest $"read: {text}"
                    | Error es -> String.concat "; " es

                Expect.stringContains
                    (problem "export const workflow = { name: n }\nexport default async () => 1")
                    "n is an expression"
                    "an expression in the metadata"

                Expect.stringContains
                    (problem "export const workflow = { name: \"x\" }")
                    "no `export default"
                    "the code"

                Expect.stringContains
                    (problem "export default async () => 1")
                    "no `export const workflow"
                    "the metadata"

                Expect.stringContains
                    (problem "export const workflow = { name: \"x\", nodes: {} }\nexport default async () => 1")
                    "workflow.nodes"
                    "no nodes in a script workflow"

                Expect.exists
                    (problems
                        """{"name":"x","script":{"language":"typescript","code":"1"},"nodes":{"a":{"run":"true"}}}""")
                    (fun p -> p.Contains "a workflow with a script has no nodes")
                    "script or nodes"

                Expect.exists
                    (problems """{"name":"x","script":{"language":"python","code":"1"}}""")
                    (fun p -> p.Contains "script.language: typescript")
                    "typescript only"
            }

            test "TypeScript builder files are told from plain code (T403b)" {
                Expect.isTrue
                    (TypeScriptFile.isBuilder "export const workflow = { name: \"x\" }\nexport function graph(w) {}\n")
                    "a function"

                Expect.isTrue (TypeScriptFile.isBuilder "export const graph = (w) => {}") "a const"

                Expect.isFalse
                    (TypeScriptFile.isBuilder "export default async (lem) => { const graph = 1 }")
                    "plain code"

                match TypeScriptFile.read "export const workflow = { name: \"x\" }\nexport function graph(w) {}\n" with
                | Error [ e ] -> Expect.stringContains e "the host's workflow worker builds it" "built by the host"
                | other -> failtest $"{other}"
            }
        ]
