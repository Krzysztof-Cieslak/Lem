---
id: 01MA7H3JTVFNH7ZZHXTDJDSDE5
anchor: let private abort
created: 2026-12-19T16:10:37Z
norm: '1'
---

Abort completes the outgoing queue before failing the incoming one: in the other order the connection saw its reads fail and could still send for a moment (T156c).
