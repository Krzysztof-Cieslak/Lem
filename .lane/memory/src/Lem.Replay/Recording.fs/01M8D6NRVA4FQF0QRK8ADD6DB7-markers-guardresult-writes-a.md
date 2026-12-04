---
id: 01M8D6NRVA4FQF0QRK8ADD6DB7
anchor: '@file'
created: 2026-11-27T00:32:22Z
norm: '1'
sig: 2b2f082221cb5cf2
body_hash: 3d562352c260d6a9
raw_hash: 29ca019f90957bd8
vouched: 2026-12-04T23:17:45Z
lines: 1-749
---

Markers.guardResult writes an empty approval list as null, as the guard's unit was journaled before approvals were kept: recorded journals must keep replaying.
