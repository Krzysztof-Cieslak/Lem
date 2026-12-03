/// `lem.workflow.templates` (spec §8.6, T406): the workflows lem ships, as Markdown workflows through the
/// `workflow` contribution type. Each is in the catalog under its name (`/ralph`, `lem workflow run
/// fix-ci`); a host's or a trusted project's workflow of the same name replaces it. They use the
/// built-in agents (`implementer`, `reviewer`, `qa`, `planner`, `explorer`). A native extension built
/// only on the public SDK. See README.md.
module Lem.Ext.WorkflowTemplates.Templates

open Lem
open Lem.Effects
open Lem.Sdk

/// The extension's id: `lem.workflow.templates`.
let id = Product.extensionId "workflow.templates"

/// `ralph`: one task worked on again and again, each attempt from a fresh session with a handoff, until
/// its check passes.
let ralph =
    """---
name: ralph
description: Work on one task until its check passes, each attempt fresh with a handoff
command: true
inputs:
  task: string
  check: string
result: ${{ work }}
---
Work in small steps and keep the check passing once it does.

## work — Until the check passes
goal:
  verify: [{ kind: command, name: check, run: "${{ inputs.check }}" }]
  context: freshHandoff
  stop: { maxIterations: 10 }

${{ inputs.task }}
"""

/// `implement-review-qa`: implement, review until approved (three rounds at most), then QA.
let implementReviewQa =
    """---
name: implement-review-qa
description: Implement a task, have it reviewed until approved (three rounds at most), then checked by QA
command: true
inputs:
  task: string
result: { verdict: "${{ rounds.review.verdict }}", qa: "${{ qa.verdict }}", summary: "${{ qa.summary }}" }
---
## rounds — Implement until the reviewer approves
loop:
  until: result.review.verdict == 'approve'
  max: 3

### implement
agent: implementer

${{ inputs.task }} If the workspace already has a change for this task, a reviewer asked for changes: read
the diff, address what it needs, and keep what is right.

### diff
needs: implement

```sh
git status --short; git diff
```

### review
agent: reviewer
input: { diff: "${{ diff.stdout }}", intent: "${{ inputs.task }}" }

## qa — Check it as a user would
agent: qa
input: { change: "${{ rounds.implement.summary }}", intent: "${{ inputs.task }}" }
"""

/// `implement-parallel`: a planner splits the task; implementers work on the steps in their own
/// worktrees, side by side; the changes come back in order (an implementer resolves conflicts); a
/// reviewer reviews the whole.
let implementParallel =
    """---
name: implement-parallel
description: Plan a task into steps, implement them side by side in worktrees, merge, then review
command: true
inputs:
  task: string
result: { steps: "${{ implement }}", verdict: "${{ review.verdict }}" }
---
## plan — Split the task into steps that can be done side by side
agent: planner
input: { goal: "${{ inputs.task }}", constraints: ["each step must be implementable on its own, in its own copy of the workspace"] }

## implement — One implementer per step, each in its own worktree
fanOut: { items: "${{ plan.steps }}", concurrency: 4 }
isolation: { provider: worktree, resolver: implementer }

### step
agent: implementer

${{ item.title }}: ${{ item.detail }} (part of: ${{ inputs.task }})

## diff
needs: implement

```sh
git status --short; git diff
```

## review — Review the whole change
agent: reviewer
input: { diff: "${{ diff.stdout }}", intent: "${{ inputs.task }}" }
"""

/// `spec`: requirements, design, tasks, each written to `docs/specs/<name>/` and approved by a person,
/// then implemented until the tests pass.
let spec =
    """---
name: spec
description: Requirements, design and tasks, each approved, then the implementation
command: true
inputs:
  name: string
  request: string
  check: { type: string, default: "dotnet test" }
result: { iterations: "${{ implement.iterations }}", verdict: "${{ review.verdict }}" }
---
Write plainly; each document is for the person who approves it.

## requirements — What is asked
agent: implementer

Write docs/specs/${{ inputs.name }}/requirements.md for this request: what the user needs, as numbered
requirements with acceptance criteria. Change nothing else. The request: ${{ inputs.request }}

## requirements-ok
wait: { approval: "Requirements for ${{ inputs.name }} (docs/specs/${{ inputs.name }}/requirements.md): go on to the design?" }
needs: requirements

## design — How
agent: implementer
when: requirements-ok.approved

Write docs/specs/${{ inputs.name }}/design.md: how the code will meet docs/specs/${{ inputs.name }}/requirements.md
(the modules, types and flows it changes). Change nothing else.

## design-ok
wait: { approval: "Design for ${{ inputs.name }} (docs/specs/${{ inputs.name }}/design.md): go on to the tasks?" }
needs: design

## tasks — In what steps
agent: implementer
when: design-ok.approved

Write docs/specs/${{ inputs.name }}/tasks.md: the design as a checklist of small tasks, each with how it is
verified. Change nothing else.

## tasks-ok
wait: { approval: "Tasks for ${{ inputs.name }} (docs/specs/${{ inputs.name }}/tasks.md): implement them?" }
needs: tasks

## implement — Until the check passes
goal:
  verify: [{ kind: command, name: check, run: "${{ inputs.check }}" }]
  protect: ["docs/specs/**"]
when: tasks-ok.approved

Implement docs/specs/${{ inputs.name }}/tasks.md (design: docs/specs/${{ inputs.name }}/design.md), ticking each
task as it is done.

## review
agent: reviewer
input: { diff: "${{ implement.diff }}", intent: "${{ inputs.request }}" }
"""

/// `fix-ci`: read a failed run's logs, classify the failure; rerun a flaky one, fix a real one until
/// the tests pass, and propose the fix as a pull request (a person approves it first).
let fixCi =
    """---
name: fix-ci
description: Fix a failing CI run: rerun it when flaky, else fix it and propose a pull request
command: true
inputs:
  run_id: string
  check: { type: string, default: "dotnet test" }
outputs: { create-pull-request: { max: 1, approval: true } }
types:
  FailureKind:
    type: object
    properties:
      kind: { type: string, enum: [flaky, real] }
      reason: { type: string }
    required: [kind, reason]
result: { kind: "${{ classify.kind }}", fixed: "${{ fix.iterations }}" }
---
Keep changes minimal. Never weaken or delete tests.

## logs — Read the failing logs

```sh
gh run view ${{ inputs.run_id }} --log-failed
```

## classify — Flaky or real?
agent: explorer
input: { question: "Is this CI failure flaky (timing, network, infrastructure) or real (the code)? Logs: ${{ logs.output }}", paths: [] }
output: FailureKind

## rerun — Rerun the failed jobs
when: classify.kind == 'flaky'

```sh
gh run rerun ${{ inputs.run_id }} --failed
```

## fix — Until the check passes
goal:
  verify: [{ kind: command, name: check, run: "${{ inputs.check }}" }]
when: classify.kind == 'real'

Make CI pass. The failure: ${{ classify.reason }}

## propose — Propose the fix
agent: implementer
when: classify.kind == 'real'
needs: fix

Propose the workspace's changes as a pull request with lem.outputs.createPullRequest: a short title, and a
body that says what failed (${{ classify.reason }}) and what changed. Change no files.
"""

/// The templates, by file name.
let templates: (string * string) list =
    [
        "ralph.md", ralph
        "implement-review-qa.md", implementReviewQa
        "implement-parallel.md", implementParallel
        "spec.md", spec
        "fix-ci.md", fixCi
    ]

let private name (file: string) = file.Substring(0, file.Length - 3)

let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description = Some "Workflow templates: ralph, implement-review-qa, implement-parallel, spec, fix-ci."
        Contributions =
            templates
            |> List.map (fun (file, _) -> Declare.contribution Workflows.contributionType (name file))
    }

let extension: Extension =
    {
        Manifest = manifest
        Activate =
            Eff.ret (
                Activation.create
                    (templates
                     |> List.map (fun (file, text) ->
                         Contribution.create Workflows.contributionType (name file) { Path = file; Text = text }))
                    []
            )
    }
