/// Agents as values (spec §7): frontmatter, Markdown agents, the built-ins, imports from Claude Code and
/// OpenCode, typed handoffs, attenuation and the catalog.
module Lem.Agents.Tests.AgentTests

open Expecto
open Lem.Contracts
open Lem.Sdk
open Lem.Agents

let private ok (result: Result<'T, 'E>) : 'T =
    match result with
    | Ok value -> value
    | Error e -> failtest $"{e}"

let private parse (yaml: string) =
    Frontmatter.parse yaml |> ok |> Json.serializeCanonical

let private reviewerMd =
    """---
name: reviewer
description: Reviews a change for correctness, scope and test quality. Read-only.
input: ReviewRequest
output: Review
model: { role: review }
capabilities: [fs.read, repo, shell.test, ledger.read, llm]
sandbox: { workspace: read-only }
context: fresh
budget: { usd: 2, turns: 30 }
ensure: ["every finding cites file:line evidence"]
---
You are a code reviewer. Judge the diff against the stated intent and settled decisions.
"""

[<Tests>]
let tests =
    testList
        "Agents"
        [
            test "frontmatter: the YAML agent files use" {
                Expect.equal
                    (parse "a: 1\nb: true\nc: ~\nd: text here")
                    """{"a":1,"b":true,"c":null,"d":"text here"}"""
                    "scalars"

                Expect.equal
                    (parse "a: [x, \"y, z\", 3]\nb: { k: v, n: [1] }")
                    """{"a":["x","y, z",3],"b":{"k":"v","n":[1]}}"""
                    "flow"

                Expect.equal
                    (parse "list:\n  - one\n  - 'two # not a comment'\nmap:\n  inner: 2 # a comment")
                    """{"list":["one","two # not a comment"],"map":{"inner":2}}"""
                    "block"

                Expect.equal (parse "list:\n- a\n- b") """{"list":["a","b"]}""" "a list at the key's indentation"

                Expect.equal
                    (parse "text: |\n  line one\n  line two\nnext: x")
                    """{"next":"x","text":"line one\nline two"}"""
                    "a block scalar"

                Expect.equal
                    (parse "items:\n  - name: a\n    size: 1\n  - name: b")
                    """{"items":[{"name":"a","size":1},{"name":"b"}]}"""
                    "maps in a list"

                Expect.isError (Frontmatter.parse "a: [1, 2") "an unclosed list"
                Expect.equal (Frontmatter.split "---\na: 1\n---\nbody\n") (Some "a: 1", "body") "split"
                Expect.equal (Frontmatter.split "no frontmatter") (None, "no frontmatter") "no frontmatter"
            }

            test "a Markdown agent, as spec §7.2 writes it" {
                let agent =
                    Definition.ofMarkdown (AgentSource.Project ".lem/agents/reviewer.md") "reviewer.md" reviewerMd
                    |> ok

                Expect.equal agent.Name "reviewer" "name"
                Expect.equal (agent.Input, agent.Output) (Some "ReviewRequest", Some "Review") "types"
                Expect.equal agent.Model (Some(ModelChoice.Role "review")) "model"

                Expect.equal
                    agent.Capabilities
                    (Some [ "fs.read"; "repo"; "shell.test"; "ledger.read"; "llm" ])
                    "capabilities"

                Expect.equal agent.Sandbox SandboxOverrides.readOnly "read-only"

                Expect.equal
                    agent.Budget
                    { AgentBudget.unlimited with
                        Usd = Some 2m
                        Turns = Some 30
                    }
                    "budget"

                Expect.equal agent.Ensure [ "every finding cites file:line evidence" ] "ensure"
                Expect.stringStarts agent.Instructions "You are a code reviewer." "the body"

                let again = Definition.ofJson agent.Source "x" "" (Definition.toJson agent) |> ok
                Expect.equal again agent "its JSON reads back"
            }

            test "definitions say everything that is wrong" {
                let errors =
                    Definition.ofMarkdown
                        AgentSource.BuiltIn
                        "1bad.md"
                        "---\nmodel: [1]\ncapabilities: [fs.read, teleport]\nbudget: { usd: -1, wall: 2d }\ncontext: later\nextra: 1\n---\n"
                    |> function
                        | Error errors -> errors
                        | Ok _ -> failtest "accepted"

                for expected in
                    [
                        "extra: unknown member"
                        "is not an agent's name"
                        "description: required"
                        "model:"
                        "unknown capability teleport"
                        "budget.usd"
                        "budget.wall"
                        "context:"
                        "instructions: required"
                    ] do
                    Expect.isTrue (errors |> List.exists (fun e -> e.Contains expected)) $"{expected} in {errors}"
            }

            test "the built-ins parse, with the types and attenuation spec §7.4 gives them" {
                let names = BuiltIns.all |> List.map _.Name
                Expect.equal names [ "implementer"; "reviewer"; "qa"; "planner"; "explorer" ] "the five"
                Expect.isEmpty Catalog.builtIn.Issues "their types exist"
                let reviewer = (Catalog.tryFind "reviewer" Catalog.builtIn).Value

                let attenuation =
                    Capabilities.attenuate Capabilities.all reviewer.Capabilities reviewer.Sandbox

                Expect.equal attenuation.Sandbox.Workspace (Some WorkspaceAccess.ReadOnly) "the reviewer is read-only"
                Expect.isFalse (Capabilities.allows attenuation.Bindings "fs.edit") "and cannot edit"
                let qa = (Catalog.tryFind "qa" Catalog.builtIn).Value

                let qaAttenuation =
                    Capabilities.attenuate Capabilities.all qa.Capabilities qa.Sandbox

                Expect.isFalse (Capabilities.allows qaAttenuation.Bindings "fs.write") "qa makes no source edits"
                Expect.isTrue (Capabilities.allows qaAttenuation.Bindings "shell.run") "qa runs commands"

                Expect.equal
                    (Catalog.describe Catalog.builtIn).Head
                    "explorer(ExploreRequest) -> Exploration: Answers a question about the codebase by reading and searching it, with the places that show the answer. Read-only."
                    "listed"
            }

            test
                "attenuation: ledger.write gives open, ask, suggest and addFinding; ledger.read, relevant and check; neither settles" {
                let writes =
                    [
                        "ledger.open"
                        "ledger.ask"
                        "ledger.suggest"
                        "ledger.addFinding"
                        "ledger.draftWhy"
                    ]

                let reads = [ "ledger.relevant"; "ledger.check" ]

                let readOnly =
                    Capabilities.attenuate Capabilities.all (Some [ "ledger.read" ]) SandboxOverrides.none

                for path in writes do
                    Expect.isFalse (Capabilities.allows readOnly.Bindings path) $"without ledger.write: no {path}"

                for path in reads do
                    Expect.isTrue (Capabilities.allows readOnly.Bindings path) $"ledger.read: {path}"

                let writeOnly =
                    Capabilities.attenuate Capabilities.all (Some [ "ledger.write" ]) SandboxOverrides.none

                for path in writes do
                    Expect.isTrue (Capabilities.allows writeOnly.Bindings path) $"ledger.write: {path}"

                for path in reads do
                    Expect.isFalse (Capabilities.allows writeOnly.Bindings path) $"without ledger.read: no {path}"

                let caller =
                    Capabilities.attenuate
                        [ "ledger.read" ]
                        (Some [ "ledger.read"; "ledger.write" ])
                        SandboxOverrides.none

                Expect.equal caller.Capabilities [ "ledger.read" ] "never more than the caller"
                Expect.isFalse (Capabilities.allows caller.Bindings "ledger.ask") "so no ask"
                let all = Capabilities.attenuate Capabilities.all None SandboxOverrides.none

                for path in all.Bindings do
                    Expect.isFalse (path.Contains "settle") $"{path}: only people settle"
            }

            test "attenuation: never more than the caller, enforced by bindings and the sandbox" {
                let caller = [ "fs.read"; "repo"; "llm" ]

                let a =
                    Capabilities.attenuate caller (Some [ "fs.read"; "fs.write"; "shell" ]) SandboxOverrides.none

                Expect.equal a.Capabilities [ "fs.read" ] "only what the caller has"
                Expect.isTrue (Capabilities.allows a.Bindings "fs.read") "reads"
                Expect.isFalse (Capabilities.allows a.Bindings "fs.write") "no writes"
                Expect.isFalse (Capabilities.allows a.Bindings "shell.run") "no shell"
                Expect.isTrue (Capabilities.allows a.Bindings "blobs.read") "output that was cut stays readable"
                Expect.equal a.Sandbox.Workspace (Some WorkspaceAccess.ReadOnly) "no fs.write: a read-only workspace"
                Expect.equal a.Sandbox.Network (Some NetworkAccess.Denied) "no net: no network"
                let all = Capabilities.attenuate Capabilities.all None SandboxOverrides.none
                Expect.equal all.Sandbox SandboxOverrides.none "everything: the sandbox as it is"
                Expect.isTrue (Capabilities.allows all.Bindings "agents.reviewer") "agents may invoke agents"
            }

            test "import from Claude Code" {
                let file =
                    "---\nname: code-reviewer\ndescription: Expert code review specialist.\ntools: Read, Grep, Glob, Bash, mcp__github__x\nmodel: sonnet\ncolor: blue\n---\nYou are a senior code reviewer.\n"

                let imported = Import.claudeCode ".claude/agents/code-reviewer.md" file |> ok
                Expect.equal imported.Agent.Name "code-reviewer" "name"

                Expect.equal
                    imported.Agent.Capabilities
                    (Some [ "fs.read"; "jobs"; "llm"; "repo"; "shell" ])
                    "tools as capabilities"

                Expect.equal imported.Agent.Model (Some(ModelChoice.Ref "anthropic/sonnet")) "the alias kept"

                Expect.equal
                    imported.Agent.Source
                    (AgentSource.Imported("claude-code", ".claude/agents/code-reviewer.md"))
                    "source"

                Expect.equal imported.Notes.Length 2 "the MCP tool and the alias are noted"

                let everything =
                    Import.claudeCode "a.md" "---\nname: a\ndescription: d\n---\nbody" |> ok

                Expect.isNone everything.Agent.Capabilities "no tools: the caller's"
            }

            test "import from OpenCode" {
                let file =
                    "---\ndescription: Reviews code for quality\nmode: subagent\nmodel: anthropic/claude-sonnet-4\ntemperature: 0.1\ntools:\n  write: false\n  edit: false\n  bash: false\npermission:\n  webfetch: deny\n---\nYou are in code review mode.\n"

                let imported = Import.openCode ".opencode/agent/review.md" file |> ok
                Expect.equal imported.Agent.Name "review" "the file's name"
                let caps = imported.Agent.Capabilities.Value
                Expect.isFalse (List.contains "fs.write" caps) "no writes"
                Expect.isFalse (List.contains "shell" caps) "no shell"
                Expect.isFalse (List.contains "net" caps) "webfetch denied"
                Expect.isTrue (List.contains "fs.read" caps) "reads"
                Expect.equal imported.Agent.Model (Some(ModelChoice.Ref "anthropic/claude-sonnet-4")) "model"
                Expect.contains imported.Notes "temperature: not imported" "noted"
            }

            test "typed handoffs: inputs and outputs are read into their types" {
                let review = (Handoffs.tryFind Handoffs.builtIn "Review").Value

                let good =
                    Json.Object [ "verdict", Json.String "approve"; "summary", Json.String "fine" ]

                Expect.equal
                    (review.Read good |> ok)
                    (Json.Object
                        [
                            "verdict", Json.String "approve"
                            "summary", Json.String "fine"
                            "findings", Json.Array []
                        ])
                    "canonical, defaults filled"

                Expect.isError
                    (review.Read(Json.Object [ "verdict", Json.String "maybe"; "summary", Json.String "x" ]))
                    "a verdict it does not know"

                Expect.equal (Handoffs.tryFind Handoffs.builtIn "string").Value.Name "string" "untyped input"

                let catalog =
                    Catalog.builtIn
                    |> Catalog.addResult
                        "x"
                        (Definition.ofJson
                            (AgentSource.Project "x.md")
                            "x"
                            "do it"
                            (Json.Object [ "description", Json.String "d"; "output", Json.String "Nope" ]))

                Expect.equal
                    (catalog.Issues |> List.map _.Message)
                    [ "output: no handoff type Nope" ]
                    "types checked at load"
            }

            test "what @lem/sdk's agent() writes reads as a definition (an extension's contribution)" {
                let json =
                    Json.parse
                        """{"name":"reviewer","description":"Reviews a change. Read-only.","input":"ReviewRequest","output":"Review","model":{"role":"review"},"capabilities":["fs.read","repo","shell.test","llm"],"sandbox":{"workspace":"read-only"},"context":"fresh","budget":{"usd":2},"ensure":["every finding cites file:line evidence"],"instructions":"You review changes."}"""
                    |> ok

                let agent = Definition.ofJson (AgentSource.Extension "acme.review") "" "" json |> ok
                Expect.equal agent.Instructions "You review changes." "instructions from the JSON"
                Expect.equal agent.Sandbox SandboxOverrides.readOnly "sandbox"
                let catalog = Catalog.builtIn |> Catalog.add agent

                Expect.equal
                    (Catalog.tryFind "reviewer" catalog).Value.Source
                    (AgentSource.Extension "acme.review")
                    "replaces the built-in"
            }

            test "an invocation: the child's first prompt, and its result read into the output type" {
                let explorer = (Catalog.tryFind "explorer" Catalog.builtIn).Value
                let output = (Catalog.outputOf Catalog.builtIn explorer).Value

                let prompt =
                    Invocation.prompt
                        explorer
                        "ExploreRequest"
                        output.Name
                        output.Schema
                        (Json.Object [ "question", Json.String "Where?" ])

                Expect.stringContains prompt "You are the `explorer` agent" "who it is"
                Expect.stringContains prompt "\"question\": \"Where?\"" "its input"
                Expect.stringContains prompt "every finding points at a file" "its checks"
                Expect.stringContains prompt "evidence item of kind `output`" "how to hand back"

                let detail = Json.Object [ "answer", Json.String "here" ]

                Expect.equal
                    (Invocation.output output "found" [ "output", "Exploration", detail ])
                    (Ok(Json.Object [ "answer", Json.String "here"; "findings", Json.Array [] ]))
                    "the output evidence, read"

                Expect.isError (Invocation.output output "found" []) "no output evidence"
                Expect.isError (Invocation.output output "found" [ "output", "x", Json.Object [] ]) "not an Exploration"
                let taskResult = (Handoffs.tryFind Handoffs.builtIn "TaskResult").Value

                Expect.equal
                    (Invocation.output taskResult "did it" [ "command", "dotnet test passed", Json.Null ])
                    (Ok(
                        Json.Object
                            [
                                "summary", Json.String "did it"
                                "evidence",
                                Json.Array
                                    [
                                        Json.Object
                                            [
                                                "kind", Json.String "command"
                                                "summary", Json.String "dotnet test passed"
                                            ]
                                    ]
                                "changes", Json.Array []
                            ]
                    ))
                    "an untyped agent's TaskResult is the turn's result"

                let task =
                    Invocation.prompt
                        (Catalog.tryFind "implementer" Catalog.builtIn).Value
                        "string"
                        "TaskResult"
                        Codec.json.Schema
                        (Json.String "Fix the bug")

                Expect.stringContains task "Fix the bug" "a task in words stays words"
            }

            test "the catalog: a later layer replaces an agent by name, an earlier one does not" {
                let mine =
                    Definition.ofMarkdown (AgentSource.Project ".lem/agents/reviewer.md") "reviewer.md" reviewerMd
                    |> ok

                let catalog = Catalog.builtIn |> Catalog.add mine
                Expect.equal (Catalog.tryFind "reviewer" catalog).Value.Source mine.Source "the project's"

                let back =
                    catalog
                    |> Catalog.add
                        { mine with
                            Source = AgentSource.Host "r.md"
                            Description = "host"
                        }

                Expect.equal
                    (Catalog.tryFind "reviewer" back).Value.Source
                    mine.Source
                    "the host's does not replace the project's"

                Expect.equal catalog.Agents.Length 5 "still five"
                Expect.equal (Definition.bindingName "code-reviewer") "codeReviewer" "binding names are camelCase"
            }
        ]
