---
id: 01M9731TB074NVK768NXTG9H7F
anchor: '@file'
created: 2026-12-07T01:49:18Z
norm: '1'
sig: db3b0ba23b6b6eca
body_hash: f91aa19745928938
raw_hash: ea6ac0ece064d501
lines: 1-1346
---

A call that stops waiting for a child run must end the parent's step it holds (release): otherwise the parent run's Complete is refused as Busy and it never ends.
