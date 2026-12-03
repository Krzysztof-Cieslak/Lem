# lem.workflow.templates

The workflows lem ships (spec §8.6, T406), as Markdown workflows through the `workflow` contribution type:
in the catalog under their names (`/ralph`, `/workflow fix-ci run_id=42`, `lem workflow run spec ...`). A
host's or a trusted project's workflow of the same name replaces one (copy it to `.lem/workflows/` to
adapt it).

| Template | Inputs | What it does |
|---|---|---|
| `ralph` | `task`, `check` | A goal: the task worked on until `check` passes, each iteration a fresh session with a handoff (10 at most) |
| `implement-review-qa` | `task` | `implementer`, then `reviewer` on the diff, again until approved (3 rounds at most), then `qa` |
| `implement-parallel` | `task` | `planner` splits the task; one `implementer` per step in its own worktree, side by side; changes merged in order (an `implementer` resolves conflicts); `reviewer` on the whole |
| `spec` | `name`, `request`, `check?` | Requirements, design, tasks (each in `docs/specs/<name>/`, each approved by a person), then a goal implements them until `check` passes; `reviewer` on the diff |
| `fix-ci` | `run_id`, `check?` | The failed run's logs; `explorer` classifies the failure (`FailureKind`); a flaky one is rerun, a real one fixed by a goal and proposed as a pull request (a safe output, approved first) |

They use the built-in agents and need `gh` for `fix-ci`. See docs/modules/workflows.md (Templates).
