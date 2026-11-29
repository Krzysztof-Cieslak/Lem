---
id: 01M8MHJF06JF2758BN88Q8D4BE
anchor: '@file'
created: 2026-11-29T20:57:29Z
norm: '1'
sig: 77acd826ec1648df
body_hash: cc5aa9e13f700600
raw_hash: 5c5cd890aec4efb6
vouched: 2026-11-29T23:52:44Z
lines: 1-1881
---

Long output a test asks of pwsh must be one object (Get-Content -Raw): PowerShell's host makes a console round trip for each object it writes, and under CI's CPU load 3,000 lines took over a minute.
