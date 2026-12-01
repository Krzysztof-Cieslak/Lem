---
id: 01M8Q76HBBBRC27Z01HDRM951D
anchor: let private isolate
created: 2026-11-30T21:53:56Z
norm: '1'
supersedes: 01M8Q5WF3PE1951RJRDVKGD1BM
---

Isolation is provider-based (workspace-copy): the host only fixes the merge order (node order after a wave, item order before a join), records each provider call as a step, makes the copy's environment, and calls the resolver; providers own how copies are made and merged. The built-in worktree provider never touches the user's index or branch (GIT_INDEX_FILE + commit-tree, detached worktrees under the data dir, git apply).
