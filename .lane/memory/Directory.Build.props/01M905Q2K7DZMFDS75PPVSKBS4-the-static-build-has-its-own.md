---
id: 01M905Q2K7DZMFDS75PPVSKBS4
anchor: '@file'
created: 2026-12-04T09:21:10Z
norm: '1'
sig: 15a767339566cc27
body_hash: f78cb8bfdb671cf6
raw_hash: 467fa7e82dd87371
lines: 1-70
---

The static build has its own ArtifactsPivots: the native link does not rerun when only StaticExecutable changes, so sharing obj with the dynamic build of the same RID publishes whichever linked last.
