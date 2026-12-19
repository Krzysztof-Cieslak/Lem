---
id: 01MA7A5DA5VG5VRAX54QXT1464
anchor: killing a spawned process kills its children
created: 2026-12-19T14:09:17Z
norm: '1'
---

A child the kill misses holds the output open, so the read-to-end must be bounded below the child's own lifetime (60 s vs sleep 300): with an unbounded read the child just exits on its own and the test passes even when Kill stops taking the whole tree.
