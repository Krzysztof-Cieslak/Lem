---
id: 01M8D6NRVA4FQF0QRK8ADD6DB7
anchor: '@file'
created: 2026-11-27T00:32:22Z
norm: '1'
sig: 06e768d866788b80
body_hash: 247afbe5b76330ed
raw_hash: 46925dc7b30e8263
vouched: 2026-12-01T22:11:56Z
lines: 1-749
---

Markers.guardResult writes an empty approval list as null, as the guard's unit was journaled before approvals were kept: recorded journals must keep replaying.
