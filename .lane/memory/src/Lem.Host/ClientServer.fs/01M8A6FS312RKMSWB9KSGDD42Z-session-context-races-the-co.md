---
id: 01M8A6FS312RKMSWB9KSGDD42Z
anchor: '@file'
created: 2026-11-25T20:31:22Z
norm: '1'
sig: db3b0ba23b6b6eca
body_hash: 5acf723c613d363d
raw_hash: f1390ae46afc2994
vouched: 2026-12-03T22:46:12Z
lines: 1-453
---

session/context races the context log's subscription with the stream forwarder: both must honour the scope's cancellation, or the request never ends.
