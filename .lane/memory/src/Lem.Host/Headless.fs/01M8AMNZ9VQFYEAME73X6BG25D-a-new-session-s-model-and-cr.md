---
id: 01M8AMNZ9VQFYEAME73X6BG25D
anchor: '@file'
created: 2026-11-26T00:39:25Z
norm: '1'
sig: db3b0ba23b6b6eca
body_hash: 8bd3bdb3b261f5c2
raw_hash: 479f6f38cb97f6af
vouched: 2026-12-03T22:46:12Z
lines: 1-432
---

A new session's model and credentials are checked (Headless.modelReady) before HostSessions.create: session creation creates the environment, which installs components; a run that cannot call its model must fail before any download.
