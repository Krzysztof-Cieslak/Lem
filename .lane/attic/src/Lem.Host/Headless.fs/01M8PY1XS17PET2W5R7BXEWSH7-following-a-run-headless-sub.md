---
id: 01M8PY1XS17PET2W5R7BXEWSH7
anchor: let private follow
created: 2026-11-30T19:14:07Z
norm: '1'
---

Following a run headless subscribes to its log (RunHost.subscribe from 0, so a run that already settled is seen) and reads its state per event; never poll with Task.Delay (EFF001: no timers outside Eff). Ctrl+C sends the run's Cancel, whose end ends the subscription.
