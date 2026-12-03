---
id: 01M8B3396E3A5ZND29XP9EM5X9
anchor: '@file'
created: 2026-11-26T04:51:21Z
norm: '1'
sig: 8e7430f31889b761
body_hash: 2055b65c74738671
raw_hash: 83675b92a58ae150
lines: 1-542
---

The lint job's Debug test step is CI's only run of Debug code: keep Lem.Effects.Tests and Lem.Aot.Tests there (network-free), since Debug compiles inline helpers and tail calls differently from the Release the os jobs test.
