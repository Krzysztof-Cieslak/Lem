# lem.outputs.github

The bundled safe-output applier for GitHub (spec §8.5, T405): it serves `github.com/**` targets for the
kinds of `lem.outputs` (`create-pull-request`, `create-issue`, `add-comment`, `push-branch`), through the
`gh` command line (with the user's `gh auth`) and git.

- **Validate**: GitHub's rules (title at most 256 characters, body at most 65536, branch names).
- **Preview**: what it would do, in Markdown (staged mode and approvals show it).
- **Apply**, idempotent by the intent's key (`<run>/outputs/<kind>/<n>`), so a step run again after a
  crash does nothing new:
  - a pull request: the workspace's changes are committed through an index of their own (the user's
    index and branch stay as they are), pushed to the branch the intent names or one named from the key
    (`lem/output-<hash>`), and the pull request opened; one already open for that branch is the result;
  - an issue or a comment: found again by a marker in its body (`<!-- lem-output: <key> -->`);
  - a branch: the same commit pushed again is no change.
- The push goes to the workspace's remote whose URL is the target, else to `https://<host>/<owner>/<repo>.git`.
  Hosts other than github.com are passed to `gh` as `GH_HOST`.

See docs/modules/workflows.md (Safe outputs).
