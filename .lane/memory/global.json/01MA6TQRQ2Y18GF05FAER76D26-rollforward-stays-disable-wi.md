---
id: 01MA6TQRQ2Y18GF05FAER76D26
anchor: '@file'
created: 2026-12-19T09:39:41Z
norm: '1'
sig: 021fb596db81e6d0
body_hash: 95f0442259cd2b89
raw_hash: 556626ce7b80caff
lines: 1-10
---

rollForward stays disable: with latestPatch, setup-dotnet installs the newest patch SDK, whose implicit Microsoft.NET.ILLink.Tasks version differs from the lock files, and CI's --locked-mode restore fails with NU1004 (main broke this way when 11.0.101 shipped). Bump sdk.version, every packages.lock.json and ALPINE_SDK_IMAGE in ci.yml together.
