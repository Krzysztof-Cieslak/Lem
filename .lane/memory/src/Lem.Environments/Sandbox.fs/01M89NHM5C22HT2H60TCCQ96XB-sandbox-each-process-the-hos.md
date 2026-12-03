---
id: 01M89NHM5C22HT2H60TCCQ96XB
anchor: '@file'
created: 2026-11-25T15:35:17Z
norm: '1'
sig: 62e8cd22b03861c8
body_hash: 6c1b75e1aecb27e8
raw_hash: 806de534ed3c491b
vouched: 2026-12-03T21:56:00Z
lines: 1-349
---

Sandbox each process the host starts for an agent (EnvHandle.Client), never envd itself: envd may be in the host's process, writes its own state, and serves processes with different policies (an agent's overrides).
