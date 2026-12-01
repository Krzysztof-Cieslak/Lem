---
id: 01M8RYEH68WJ2G7H9105SP564W
anchor: let rec idleTurn
created: 2026-12-01T13:59:29Z
norm: '1'
---

Never prompt a session that is still running a turn from before a restart: SessionHost.state starts its actor, whose recovery abandons the cut turn asynchronously, and a session is held after an abandoned turn, so a prompt queued before the abandon is never started. Wait for TurnEnded of the running turn, then prompt (a prompt to a held session starts a turn).
