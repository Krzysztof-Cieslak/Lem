---
id: 01M89117FP4NJ7YTHP5GS3YKTR
anchor: '@file'
created: 2026-11-25T09:36:48Z
norm: '1'
sig: 62e8cd22b03861c8
body_hash: 4f9fa98286e68672
raw_hash: 7825794a2b06925d
vouched: 2026-12-03T21:56:00Z
lines: 1-1040
---

Actor replies and in-memory log wake-ups run on the appending thread: hand them on with `later` before reading the log or sending again; a subscription started inside an append spins forever and blocks the actor.
