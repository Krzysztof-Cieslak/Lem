---
id: 01M89117FP4NJ7YTHP5GS3YKTR
anchor: '@file'
created: 2026-11-25T09:36:48Z
norm: '1'
sig: 62e8cd22b03861c8
body_hash: 4d4d556d89451303
raw_hash: 4b75affbfb0e0f75
vouched: 2026-12-04T16:25:37Z
lines: 1-1040
---

Actor replies and in-memory log wake-ups run on the appending thread: hand them on with `later` before reading the log or sending again; a subscription started inside an append spins forever and blocks the actor.
