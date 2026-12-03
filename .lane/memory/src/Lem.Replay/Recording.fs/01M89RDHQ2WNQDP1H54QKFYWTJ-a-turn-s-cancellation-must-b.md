---
id: 01M89RDHQ2WNQDP1H54QKFYWTJ
anchor: '@file'
created: 2026-11-25T16:25:29Z
norm: '1'
sig: 2b2f082221cb5cf2
body_hash: f34fe352692fbd5e
raw_hash: e9aa14de0a3a3c81
vouched: 2026-12-03T23:19:04Z
lines: 1-573
---

A turn's cancellation must be journaled (Turn.Cancelled) before the turn's own token is cancelled: replay fires it when everything recorded before it has happened, so in-flight calls must complete after the marker.
