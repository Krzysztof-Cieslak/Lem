---
id: 01M8A6FS312RKMSWB9KSGDD42Z
anchor: '@file'
created: 2026-11-25T20:31:22Z
norm: '1'
sig: db3b0ba23b6b6eca
body_hash: 05f310a5159d0130
raw_hash: 548bade7c1175527
vouched: 2026-12-05T14:53:03Z
lines: 1-453
---

session/context races the context log's subscription with the stream forwarder: both must honour the scope's cancellation, or the request never ends.
