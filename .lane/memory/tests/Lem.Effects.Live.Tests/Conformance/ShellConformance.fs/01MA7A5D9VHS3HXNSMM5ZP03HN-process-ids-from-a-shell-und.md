---
id: 01MA7A5D9VHS3HXNSMM5ZP03HN
anchor: let private alive
created: 2026-12-19T14:09:17Z
norm: '1'
---

Process ids from a shell under test belong to its PID namespace (envd in Docker runs without --pid=host): probe them through that shell, never /proc or Get-Process on the test host. The container's PID 1 (sleep) never reaps, so a killed child stays a zombie: Z/X count as dead.
