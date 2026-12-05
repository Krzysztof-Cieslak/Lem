---
id: 01M88SKZNSFTV5SVZRSH28JQEY
anchor: '@file'
created: 2026-11-25T07:27:14Z
norm: '1'
sig: d2a5dd7bb22559ab
body_hash: 6e0b07df26a5f589
raw_hash: db1ec9660d65b3db
vouched: 2026-12-05T21:01:54Z
lines: 1-703
---

fs.read checks the exclusions before touching the file: an excluded file's bytes must never reach the kernel, not even in an error.
