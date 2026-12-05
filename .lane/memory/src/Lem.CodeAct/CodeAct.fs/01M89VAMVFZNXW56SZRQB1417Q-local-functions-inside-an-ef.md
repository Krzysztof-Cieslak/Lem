---
id: 01M89VAMVFZNXW56SZRQB1417Q
anchor: '@file'
created: 2026-11-25T17:16:20Z
norm: '1'
sig: 652f623c99bf49d7
body_hash: c83671b0606d8aee
raw_hash: ff48f56c3d7b9af7
vouched: 2026-12-05T21:01:53Z
lines: 1-946
---

Local functions inside an eff/effResult block must have concrete types (annotate the Eff's environment): a generalized local function makes the block fail FS3511 in Debug, which Release hides.
