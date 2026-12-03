---
id: 01M8RP11WA7R4457CJVZKBFYYF
anchor: let compile
created: 2026-12-01T11:32:19Z
norm: '1'
---

Scripts run with dotnet fsi (lem is Native AOT: no F# compiler inside); the library prints LEM-WORKFLOW <IR> lines when LEM_WORKFLOWS_EXPORT=1. A script with no workflows and lem.fsx itself compile to Error [] (not workflows, no issue). The cache is per host and keyed by the script's text only: a #load'ed file's change does not invalidate it.
