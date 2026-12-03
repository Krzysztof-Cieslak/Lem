---
id: 01M89MKXGKK8AXMYTM5JM9WXHB
anchor: '@file'
created: 2026-11-25T15:19:03Z
norm: '1'
sig: aea2e01ee52e4c76
body_hash: '1925323748713090'
raw_hash: a4cc13476f0c67f2
vouched: 2026-11-28T23:14:18Z
lines: 1-184
---

lem auth runs under the data directory's host lock, like a host: the file credential store stages writes under a fixed name, so only one process may write a data directory's credentials at a time.
