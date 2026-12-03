---
id: 01M8Q8DD0SNT3DT81QQMAMDS3J
anchor: let lane
created: 2026-11-30T22:15:09Z
norm: '1'
---

lane is not safe to run concurrently in one repository (lane new writes .git/config; lane ls refreshes every lane's index, taking its lock): every lane-provider operation runs under laneGate. lane new --dirty copies the main checkout's state, not the current lane's, so lanes branch from a snapshot commit instead; lane merge into a branch checked out in a linked worktree leaves that checkout stale, so land: lane brings it forward with read-tree -m -u.
