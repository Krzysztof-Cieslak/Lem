# lem.copy.worktree

The `worktree` workspace-copy provider (spec §8.3, T304d), bundled with lem. An isolated workflow node
(`isolation: "worktree"`, or each item of an isolated fan-out) works in a git worktree detached at a
commit of the workspace's current state, made through an index of its own (the user's index and
branch stay as they are), under the host's `worktrees` directory. Its changes come back as a binary
patch applied with `git apply`; one that does not apply is a conflict, and the worktree is kept.

Settings: `sandbox` (a sandbox driver for the copy's environment), `network` (a network policy), `root`
(where worktrees go).

See docs/modules/workflows.md (Isolation).
