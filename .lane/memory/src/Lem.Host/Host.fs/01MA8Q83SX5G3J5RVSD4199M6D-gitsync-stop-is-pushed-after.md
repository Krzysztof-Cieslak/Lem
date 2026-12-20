---
id: 01MA8Q83SX5G3J5RVSD4199M6D
anchor: '@file'
created: 2026-12-20T03:17:12Z
norm: '1'
sig: db3b0ba23b6b6eca
body_hash: dfb6d1918fbc7444
raw_hash: bf456002c17d0e6c
lines: 1-1811
---

GitSync.stop is pushed after the ledger's stop so it runs first (cleanup is LIFO): the exporter must end before the ledger's actors stop.
