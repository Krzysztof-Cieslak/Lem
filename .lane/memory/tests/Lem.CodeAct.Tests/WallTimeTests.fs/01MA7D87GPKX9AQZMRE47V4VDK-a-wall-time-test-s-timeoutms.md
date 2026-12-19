---
id: 01MA7D87GPKX9AQZMRE47V4VDK
anchor: Blocking
created: 2026-12-19T15:03:15Z
norm: '1'
---

A wall-time test's timeoutMs counts from the cell's start, before its host call reaches the guard (where the clock pauses), plus a 1 s grace: keep it well above how long a slow CI machine takes to get the call to the agent (2000 ms), and assert the call was invoked (Abandon names the run either way).
