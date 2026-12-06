/// Markdown workflows (`lem.workflow.markdown`, T305b) compiled to the workflow IR, each checked by the
/// workflows' own validation.
module Lem.Ext.WorkflowMarkdown.Tests.MarkdownTests

open Expecto
open Lem.Contracts
open Lem.Workflows
open Lem.Ext.WorkflowMarkdown

let private catalogs: Catalogs =
    {
        AgentExists = fun name -> List.contains name [ "implementer"; "reviewer" ]
        AgentOutput = fun _ -> None
        CopyProviderExists = fun name -> name = "lane"
        WorkflowNamed = fun _ -> None
        EnvExists = fun _ -> true
        OutputKind = fun _ -> Some(Json.Object [])
        ExtNode = fun _ -> None
        ScriptLanguage = fun language -> language = "typescript"
    }

let private compiled (text: string) : Json =
    match WorkflowMarkdown.compile "/w/.lem/workflows/fix-ci.md" text with
    | Ok ir -> ir
    | Error problems -> failtest $"{problems}"

let private at (path: string list) (json: Json) : Json option =
    path
    |> List.fold (fun j name -> j |> Option.bind (Json.tryField name)) (Some json)

let private fixCi =
    """---
description: Fix a failing CI run
command: true
inputs:
  run_id: string
budget: { usd: 15 }
result: ${{ review.summary }}
---
# Fix CI

Keep changes minimal.
Never weaken or delete tests.

## logs — Read the failing logs

```sh
gh run view ${{ inputs.run_id }} --log-failed
```

The logs of the failed jobs.

## fix
goal:
  verify: [{ kind: command, name: test, run: dotnet test }]
needs: logs
isolation: lane

Make CI pass. The failure: ${{ logs.output }}

## review
```yaml
agent: reviewer
retry: 1
```

Review the change: ${{ fix.diff }}
"""

[<Tests>]
let tests =
    testList
        "Markdown workflows"
        [
            test "frontmatter, instructions, and a node per section: fences, text as input and objective" {
                let ir = compiled fixCi
                Expect.equal (at [ "name" ] ir) (Some(Json.String "fix-ci")) "the name is the file's"
                Expect.equal (at [ "command" ] ir) (Some(Json.Bool true)) "frontmatter members"

                Expect.equal
                    (at [ "instructions" ] ir)
                    (Some(Json.String "Keep changes minimal.\nNever weaken or delete tests."))
                    "the text before the first section, without the title"

                Expect.equal
                    (at [ "nodes"; "logs"; "run" ] ir)
                    (Some(Json.String "gh run view ${{ inputs.run_id }} --log-failed"))
                    "a sh fence is the command"

                Expect.equal
                    (at [ "nodes"; "logs"; "title" ] ir)
                    (Some(Json.String "Read the failing logs"))
                    "the title"

                Expect.equal
                    (at [ "nodes"; "fix"; "goal"; "objective" ] ir)
                    (Some(Json.String "Make CI pass. The failure: ${{ logs.output }}"))
                    "a goal's objective is its text"

                Expect.equal (at [ "nodes"; "fix"; "isolation" ] ir) (Some(Json.String "lane")) "members"

                Expect.equal
                    (at [ "nodes"; "review"; "input" ] ir)
                    (Some(Json.String "Review the change: ${{ fix.diff }}"))
                    "an agent's input is its text (members in a yaml fence)"

                Expect.equal (at [ "nodes"; "review"; "retry" ] ir) (Some(Json.int 1)) "from the fence"

                match Validate.json catalogs ir with
                | Ok plan ->
                    Expect.equal
                        plan.Waves
                        [ [ "logs" ]; [ "fix" ]; [ "review" ] ]
                        "it validates, edges from its references"
                | Error problems -> failtest $"{problems}"
            }

            test "### sections are the body of a fanOut or loop section" {
                let ir =
                    compiled
                        """---
name: parallel
inputs:
  items: array
---
## each
fanOut:
  items: ${{ inputs.items }}
  concurrency: 2
  result: ${{ say.stdout }}
isolation: lane

### make
```bash
echo ${{ item }} > out-${{ index }}.txt
```

### say
run: cat out-${{ index }}.txt
needs: make

## again
loop:
  until: result.exitCode == 0
  max: 2

### try
```sh
make
```
"""

                Expect.equal
                    (at [ "nodes"; "each"; "fanOut"; "nodes"; "make"; "run" ] ir)
                    (Some(Json.String "echo ${{ item }} > out-${{ index }}.txt"))
                    "a body's node"

                Expect.equal
                    (at [ "nodes"; "each"; "fanOut"; "nodes"; "say"; "needs" ] ir)
                    (Some(Json.String "make"))
                    "its members"

                Expect.equal
                    (at [ "nodes"; "again"; "loop"; "nodes"; "try"; "run" ] ir)
                    (Some(Json.String "make"))
                    "a loop's body"

                Expect.isOk (Validate.json catalogs ir) "it validates"
            }

            test "text for other nodes is notes; headings in fences are text; nodes in the frontmatter too" {
                let ir =
                    compiled
                        """---
name: notes
nodes:
  first: { run: echo first }
---
## second
run: echo second
needs: first

This explains the step.

```markdown
## not-a-node
```
"""

                Expect.equal (at [ "nodes"; "first"; "run" ] ir) (Some(Json.String "echo first")) "from the frontmatter"
                Expect.equal (at [ "nodes"; "second"; "run" ] ir) (Some(Json.String "echo second")) "from a section"
                Expect.isNone (at [ "nodes"; "not-a-node" ] ir) "a heading in a fence"
                Expect.isNone (at [ "nodes"; "second"; "input" ] ir) "notes are not inputs"
                Expect.isOk (Validate.json catalogs ir) "it validates"
            }

            test "problems name their lines" {
                let problems text =
                    match WorkflowMarkdown.compile "/w/x.md" text with
                    | Error problems -> problems
                    | Ok ir -> failtest $"compiled: {ir}"

                Expect.exists
                    (problems "---\nname: x\n---\n## bad heading!\nrun: x\n")
                    (fun p -> p.StartsWith "line 4:")
                    "a heading that is not an id"

                Expect.exists
                    (problems "---\nname: x\n---\n\n## a\nrun: [1, 2\n")
                    (fun p -> p.StartsWith "line 6:")
                    "YAML that does not read"

                Expect.exists
                    (problems "## a\nrun: x\n\n```sh\ny\n```\n")
                    (fun p -> p.Contains "both in run and in a sh fence")
                    "two commands"

                Expect.exists (problems "---\nname: x\n---\njust text\n") (fun p -> p.Contains "no nodes") "no nodes"

                Expect.equal
                    (WorkflowMarkdown.compile "/w/README.md" "# Our workflows\n\nThey live here.\n")
                    (Error [])
                    "a file with neither frontmatter nor sections is not a workflow, and no problem"

                Expect.exists
                    (problems "---\nname: [x\n---\n## a\nrun: x\n")
                    (fun p -> p.StartsWith "frontmatter:")
                    "frontmatter"
            }
        ]
