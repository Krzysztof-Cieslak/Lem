---
id: 01M8QC4X57XEV2NPK613X07ZSG
anchor: let inlineSubs
created: 2026-11-30T23:20:25Z
norm: '1'
---

A run never refers to the catalog: subs by name are inlined when the run starts (HostWorkflows.resolve), so its input holds everything it runs and replay does not depend on the files in .lem/workflows (which may change).
