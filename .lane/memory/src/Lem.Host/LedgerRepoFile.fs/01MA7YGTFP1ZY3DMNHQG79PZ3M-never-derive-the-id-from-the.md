---
id: 01MA7YGTFP1ZY3DMNHQG79PZ3M
anchor: let rootCommit
created: 2026-12-19T20:05:03Z
norm: '1'
---

Never derive the id from the root commit alone: git searches upward, so every workspace below one repository (or inside an unrelated ancestor repo) would share it, and the data directory's working store is shared across workspaces; mix in rev-parse --show-prefix (ofRoot).
