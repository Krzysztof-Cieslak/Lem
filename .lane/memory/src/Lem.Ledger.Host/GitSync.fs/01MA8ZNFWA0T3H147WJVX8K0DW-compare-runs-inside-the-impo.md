---
id: 01MA8ZNFWA0T3H147WJVX8K0DW
anchor: compare
created: 2026-12-20T05:44:19Z
norm: '1'
---

compare runs inside the importer's run, i.e. only when the fingerprint (HEAD + .lem/ledger listing + the refs' files) changed: refs created, moved or deleted change it, so they are seen at the next sync. Projection.Git is in memory only; flags survive restarts because InGit entries persist and the start sync compares again.
