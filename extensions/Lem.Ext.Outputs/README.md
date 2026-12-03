# lem.outputs

The bundled safe-output kinds (spec §8.5, T405): what a workflow may ask a system outside to do,
provider-neutral. A workflow declares the kinds its agents may use (`outputs: {"create-pull-request":
{"max": 1}}`); agents call `lem.outputs.createPullRequest({...})`, which records the intent; the workflow
applies it after its graph, through the applier that serves its target (`lem.outputs.github` for
`github.com/**`).

| Kind | Intent | Result |
|---|---|---|
| `create-pull-request` | `title`, `body?`, `branch?`, `base?`, `draft?` | `url`, `number`, `branch?` |
| `create-issue` | `title`, `body?`, `labels?` | `url`, `number` |
| `add-comment` | `number`, `body` | `url` |
| `push-branch` | `branch`, `message?` | `branch`, `commit` |

There is no generic kind (a webhook, an HTTP request): every system gets kinds with schemas and an
applier that validates them. See docs/modules/workflows.md (Safe outputs).
