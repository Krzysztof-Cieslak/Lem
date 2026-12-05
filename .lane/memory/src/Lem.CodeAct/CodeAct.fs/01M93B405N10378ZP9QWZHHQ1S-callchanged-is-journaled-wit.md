---
id: 01M93B405N10378ZP9QWZHHQ1S
anchor: journalChanged
created: 2026-12-05T14:53:20Z
norm: '1'
---

CallChanged is journaled with the snapshot before the call (taken before the step loop moves its snapshot on) and before the receipt; with CallStarted.Snapshot it is the only record of what the agent changed (undo and session/changes read it).
