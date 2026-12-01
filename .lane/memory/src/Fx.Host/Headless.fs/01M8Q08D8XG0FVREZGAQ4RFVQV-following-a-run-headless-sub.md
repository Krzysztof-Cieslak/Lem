---
id: 01M8Q08D8XG0FVREZGAQ4RFVQV
anchor: let private follow
created: 2026-11-30T19:52:37Z
norm: '1'
supersedes: 01M8PY1XS17PET2W5R7BXEWSH7
---

Following a run headless subscribes to its log (RunHost.subscribe from 0, so a run that already settled is seen) and folds the feed (Reset, then Run.evolve per event): never ask the run's actor from inside its own subscription, and never poll with Task.Delay (EFF001). Ctrl+C sends the run's Cancel, whose end ends the subscription.
