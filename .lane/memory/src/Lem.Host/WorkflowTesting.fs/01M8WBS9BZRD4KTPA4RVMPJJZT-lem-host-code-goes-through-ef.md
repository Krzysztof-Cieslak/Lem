---
id: 01M8WBS9BZRD4KTPA4RVMPJJZT
anchor: module WorkflowTesting
created: 2026-12-02T21:50:16Z
norm: '1'
---

Lem.Host code goes through Eff (analyzers EFF001-006): no Process, File, Directory, DateTime, Guid or Task.Delay; tests' scratch dirs live under <data>/tests/<id>. A skipped workflow node is a Done step of kind 'skip' (its output {skipped: reason}), not StepOutcome.Skipped. Headless follow can return before RunHost.state shows the end: re-read until the status matches.
