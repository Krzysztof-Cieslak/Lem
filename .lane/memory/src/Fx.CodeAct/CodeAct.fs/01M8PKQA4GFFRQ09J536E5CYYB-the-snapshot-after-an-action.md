---
id: 01M8PKQA4GFFRQ09J536E5CYYB
anchor: let changesAfter
created: 2026-11-30T16:13:34Z
norm: '1'
---

The snapshot after an action is the one before the next (the step loop keeps it): a call's journaled snapshot is the workspace before it, and each receipt shows only its own action's changes. read takes no snapshot; equal trees skip the diff.
