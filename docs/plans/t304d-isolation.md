# T304d: workflow isolation (worktrees and merge)

Spec §8.3 (`Isolation`), §9. Part of [workflows-and-goals.md](workflows-and-goals.md); follows
[t304b-control-flow.md](t304b-control-flow.md).

The case: a planner splits the work, a fan-out runs N coding agents at once. In one working directory
they write over each other and break each other's builds. Each needs its own copy of the workspace, and
their changes need to come back one by one.

## Decisions

1. **Syntax**: `isolation: "worktree"` (or `{ worktree: true, resolver: "<agent>" }`) on any node. On a
   `fanOut` it isolates **each item**; on other nodes, the node (its body, for a loop).
2. **The copy is a git worktree** of the workspace's repository, detached at a **base commit** made from
   the workspace's current state (tracked changes and untracked files that are not ignored) without
   touching the user's index or branch (a temporary index: `git add -A`, `write-tree`, `commit-tree`).
   So earlier nodes' uncommitted edits are in every copy. Worktrees live under the host's data directory
   (`worktrees/<run>/<step>`), outside the workspace.
3. **Each worktree is an environment**: the host creates one from the workspace's spec with the
   worktree as its workspace (`existing`), so agents' sessions, goals' workers and checks, and commands
   all work there (their hands are the worktree's). The local provider only, for now: isolation in an
   environment whose workspace is not a local directory fails with a clear message (T304f).
4. **Changes come back as patches**: after the isolated work ends, `git add -A` in the worktree and
   `git diff --cached --binary <base>` is the patch (recorded in the step's output). Patches are applied
   to the enclosing workspace with `git apply --binary` in a **fixed order**: a node's when it ends; a
   fan-out's in item order after the join, successful items only (a failed item's changes are
   dropped, and evidence says so). An empty patch changes nothing.
5. **Conflicts**: `git apply --check` first. A patch that does not apply fails the node with the
   files and git's message, and the worktree is kept for inspection (its path in the error). With a
   `resolver`, an agent run in the enclosing workspace gets the patch and the message and integrates it;
   then the next patch.
6. **Durable**: each part is a step (`<id>/isolate`: base, path, environment; the work; `<id>/patch`;
   `<id>/merge`; `<id>/cleanup`), so a restart answers what was done from the log and redoes only the
   rest; creating a worktree again replaces a half-made one.
7. **Nesting**: places carry their workspace (environment and directory), so isolation inside isolation
   works from the enclosing worktree; sub workflows and goals get the environment in their run's input.

## Providers (after review)

How a copy is made is an extension point, not a fixed worktree: `workspace-copy` providers (F# and
TypeScript) prepare a copy (a local directory and/or environment spec members: a sandbox, a remote
machine), collect its changes in their own terms, merge them their own way, and discard it. The
worktree above is the built-in `worktree` provider. The host keeps what must hold whatever the provider:
the merge order, the resolver, durable steps. `merge: none` leaves the changes in the copy (a lane's
branch for a person to review). A `lane` provider is T304g; remote machines need T304f's environments.

## Tests

- `tests/Lem.Workflows.Tests`: the syntax, refused combinations.
- `tests/Lem.Host.Tests` (`workflows:`), on a git repository: a fan-out of 3 items, each writing the
  same new file name and its own file in its own worktree (no interference), merged in item order with
  a conflict detected (no resolver: the node fails naming the file), and a fan-out whose items touch
  different files merged cleanly with an uncommitted change made before it present in every copy; an
  isolated agent node; a resolver integrating a conflicting patch; replayed.
