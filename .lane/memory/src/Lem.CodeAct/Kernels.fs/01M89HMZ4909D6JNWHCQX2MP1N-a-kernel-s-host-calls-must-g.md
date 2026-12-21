---
id: 01M89HMZ4909D6JNWHCQX2MP1N
anchor: '@file'
created: 2026-11-25T14:27:12Z
norm: '1'
sig: 652f623c99bf49d7
body_hash: 16b5261197b84818
raw_hash: 8bd3adaf2e75c433
vouched: 2026-12-21T12:54:13Z
lines: 1-418
---

A kernel's host calls must go through the running turn's guard (SessionKernel.Guard, set before each action), never the guard of the turn that launched it: hands, and so grants, are per turn.
