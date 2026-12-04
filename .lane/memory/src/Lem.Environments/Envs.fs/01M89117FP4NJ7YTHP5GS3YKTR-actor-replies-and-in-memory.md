---
id: 01M89117FP4NJ7YTHP5GS3YKTR
anchor: '@file'
created: 2026-11-25T09:36:48Z
norm: '1'
sig: 62e8cd22b03861c8
body_hash: ae385387a8d9740d
raw_hash: a2d3bfbc6602991e
vouched: 2026-12-04T11:24:45Z
lines: 1-1040
---

Actor replies and in-memory log wake-ups run on the appending thread: hand them on with `later` before reading the log or sending again; a subscription started inside an append spins forever and blocks the actor.
