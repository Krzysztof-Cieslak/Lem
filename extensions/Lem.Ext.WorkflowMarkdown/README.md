# lem.workflow.markdown

Markdown workflows (spec §8.4, T305b), bundled with lem: a `workflow-format` for `.md` files in the
workflow folders (`.lem/workflows`, the host's `workflows`).

~~~markdown
---
name: fix-ci
description: Fix a failing CI run
command: true
inputs:
  run_id: string
budget: { usd: 15 }
result: ${{ review.verdict }}
---
Keep changes minimal. Never weaken or delete tests.

## logs — Read the failing logs

```sh
gh run view ${{ inputs.run_id }} --log-failed
```

## fix
goal:
  verify: [{ kind: command, name: test, run: dotnet test }]
needs: logs

Make CI pass. The failure: ${{ logs.output }}

## review
agent: reviewer
input: { diff: "${{ fix.diff }}", intent: fix CI }
~~~

- The frontmatter holds the IR's top-level members; `name` defaults to the file's name.
- The text before the first `##` heading is the workflow's instructions (a leading `# Title` is not).
- Each `## <id>` section (optionally `— title`) is a node: its members as `key: value` lines at its
  start or a ```yaml fence; a ```sh fence is a `run` node's command; its text is an agent node's input
  (a task) or a goal node's objective, and otherwise notes for people.
- `###` sections inside a `fanOut` or `loop` section are its body's nodes.
- Problems name their line.

See docs/modules/workflows.md (Markdown workflows).
