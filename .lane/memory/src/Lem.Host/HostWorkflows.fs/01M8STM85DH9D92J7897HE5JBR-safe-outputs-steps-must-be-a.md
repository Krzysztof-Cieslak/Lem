---
id: 01M8STM85DH9D92J7897HE5JBR
anchor: let private applyOutputs
created: 2026-12-01T22:11:57Z
norm: '1'
---

Safe outputs' steps must be answerable from the log alone: replay services have no workspace and no appliers, so the workspace path is read inside the steps' work (withPlaced), and evidence details are Json.canonicalize'd (the store keeps JSON canonical; RunReplay compares the end's evidence exactly).
