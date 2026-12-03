/// Agents (T213, docs/modules/agents.md): frontmatter, Markdown agents and the built-ins, imports from
/// Claude Code and OpenCode, attenuation, typed handoffs, the child's first prompt, and data that holds a
/// handle through its JSON.
module Lem.Aot.Scenarios.Agents

open Lem.Contracts
open Lem.Sdk
open Lem.Kernel
open Lem.Agents

let private agents =
    Scenario.lines "agents" (fun () ->
        let lines = ResizeArray<string>()

        let show (result: Result<'T, 'E>) (f: 'T -> string) =
            match result with
            | Ok value -> f value
            | Error e -> "error " + string e

        lines.Add(
            show
                (Frontmatter.parse "a: [x, \"y\"]\nb:\n  c: 1\n  d:\n    - e\nf: |\n  one\n  two")
                Json.serializeCanonical
        )

        for agent in Catalog.builtIn.Agents do
            lines.Add(Json.serializeCanonical (Definition.toJson agent))

        lines.AddRange(Catalog.describe Catalog.builtIn)

        lines.Add(
            show
                (Import.claudeCode
                    "r.md"
                    "---\nname: r\ndescription: d\ntools: Read, Bash, mcp__x\nmodel: opus\n---\nbody")
                (fun i ->
                    Json.serializeCanonical (Definition.toJson i.Agent)
                    + " notes: "
                    + String.concat "; " i.Notes)
        )

        lines.Add(
            show
                (Import.openCode
                    "o.md"
                    "---\ndescription: d\ntools:\n  bash: false\npermission:\n  edit: deny\n---\nbody")
                (fun i -> Json.serializeCanonical (Definition.toJson i.Agent))
        )

        let reviewer = (Catalog.tryFind "reviewer" Catalog.builtIn).Value

        let attenuation =
            Capabilities.attenuate [ "fs.read"; "repo"; "llm" ] reviewer.Capabilities reviewer.Sandbox

        lines.Add(string attenuation + " " + String.concat "," attenuation.Bindings)
        let review = (Handoffs.tryFind Handoffs.builtIn "Review").Value

        lines.Add(
            show
                (review.Read(Json.Object [ "verdict", Json.String "approve"; "summary", Json.String "ok" ]))
                Json.serializeCanonical
        )

        lines.Add(show (review.Read(Json.Object [ "verdict", Json.String "no" ])) Json.serializeCanonical)

        lines.Add(
            Invocation.prompt
                reviewer
                "ReviewRequest"
                review.Name
                review.Schema
                (Json.Object [ "diff", Json.String "d"; "intent", Json.String "i" ])
        )

        let data =
            """{"kind":"inline","value":{"a":null,"look":{"kind":"handle"}},"refs":[{"path":["a"],"value":{"kind":"handle","handle":"h-1","type":"AgentRun","preview":{"text":"run","truncated":false}}}]}"""

        match Codec.decodeText ValueCodecs.value data with
        | Ok value ->
            lines.Add(string value)
            lines.Add(Json.serializeCanonical (ValueCodecs.value.Encode value))
            lines.Add((Value.preview Limits.defaults value).Text)
        | Error issues -> lines.Add(Issue.render issues)

        List.ofSeq lines)

let scenarios = [ agents ]
