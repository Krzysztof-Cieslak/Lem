# lem.copy.lane

The `lane` workspace-copy provider (spec §8.3, T304g), bundled with lem. An isolated workflow node
(`isolation: { "provider": "lane" }`, or each item of an isolated fan-out) works in a lane (`lane new`),
its work committed on the lane's branch.

Settings:

- `land`: `patch` (the default: the lane branches from a commit of the workspace's current state,
  uncommitted work included, and its changes come back with `git apply`, into a dirty workspace too) or
  `lane` (the lane branches from the workspace's clean branch and comes back with `lane merge`, its
  commits kept; a lane checkout is brought up to date afterwards);
- `prefix`: lanes' names, `<prefix>-<key>-<hash>` (`lem` by default).

A lane whose changes do not come back (a conflict, `merge: "none"`) is kept for review; the others are
removed (`lane rm`). It needs `lane` installed and set up in the repository (`lane init`). lane is not
safe to run twice at once in one repository, so the provider runs one lane operation at a time (the work
in the lanes still runs at once).

See docs/modules/workflows.md (Isolation).
