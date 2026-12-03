---
id: 01M8Q5WF3PE1951RJRDVKGD1BM
anchor: let private isolate
created: 2026-11-30T21:30:57Z
norm: '1'
---

Isolation never touches the user's index or branch: the base commit is made through GIT_INDEX_FILE (an index of its own under the git dir) with commit-tree, worktrees are detached under the host's data dir, and changes come back with git apply (no commits). Patches are applied in a fixed order (node order after a wave, item order before a join) so the result is deterministic.
