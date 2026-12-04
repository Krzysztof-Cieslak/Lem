---
id: 01M8ZA31SQ0TRV3V85A866X98X
anchor: '@file'
created: 2026-12-04T01:18:23Z
norm: '1'
sig: 15a767339566cc27
body_hash: 60c7595bb88fbb42
raw_hash: cfb852e6b6770f53
lines: 1-46
---

A static binary cannot dlopen: every libc P/Invoke needs a DirectPInvoke entry, one per symbol, because a blanket libc entry fails to link on the macOS-only $INODE64 entry points.
