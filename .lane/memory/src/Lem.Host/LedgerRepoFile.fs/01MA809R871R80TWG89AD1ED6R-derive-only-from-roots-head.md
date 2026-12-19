---
id: 01MA809R871R80TWG89AD1ED6R
anchor: let rootCommit
created: 2026-12-19T20:36:08Z
norm: '1'
---

Derive only from roots HEAD reaches (rev-list --max-parents=0 HEAD), never --all: notes, orphan branches, remotes and local-only branches differ between clones, so --all made clones disagree. The remaining limit (a branch before a merge of unrelated histories) is documented in ledger.md.
