---
id: 01M8D6NRVA4FQF0QRK8ADD6DB7
anchor: '@file'
created: 2026-11-27T00:32:22Z
norm: '1'
sig: 2b2f082221cb5cf2
body_hash: f34fe352692fbd5e
raw_hash: e9aa14de0a3a3c81
vouched: 2026-12-03T23:19:05Z
lines: 1-749
---

Markers.guardResult writes an empty approval list as null, as the guard's unit was journaled before approvals were kept: recorded journals must keep replaying.
