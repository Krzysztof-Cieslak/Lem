---
id: 01M8ABXW4H8AD567QY9481C7X8
anchor: '@file'
created: 2026-11-25T22:06:27Z
norm: '1'
sig: 62e8cd22b03861c8
body_hash: 4d4d556d89451303
raw_hash: 4b75affbfb0e0f75
vouched: 2026-12-04T16:25:37Z
lines: 1-1269
---

Reads (Get, List, Open, Snapshot) must go through snapshot(), the newer of the actor's published state and the one a wait returned: the actor appends (waking log followers) before it publishes, so its published state can be behind a result already returned.
