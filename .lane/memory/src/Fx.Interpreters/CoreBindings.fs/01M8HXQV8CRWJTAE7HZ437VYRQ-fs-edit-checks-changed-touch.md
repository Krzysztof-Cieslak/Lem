---
id: 01M8HXQV8CRWJTAE7HZ437VYRQ
anchor: let private unseen
created: 2026-11-28T20:32:25Z
norm: '1'
---

fs.edit checks Changed.Touched (lines old matched or wrote, in the version read), not the trimmed hunks: a pure insertion still checks the line it matched. fs.editRange never checks (anchor lines are seen).
