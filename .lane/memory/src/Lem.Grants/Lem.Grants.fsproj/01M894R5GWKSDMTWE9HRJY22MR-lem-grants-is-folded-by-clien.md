---
id: 01M894R5GWKSDMTWE9HRJY22MR
anchor: '@file'
created: 2026-11-25T10:41:46Z
norm: '1'
sig: 81590f63c7cc7524
body_hash: 32808b78e46e7ddd
raw_hash: 09a2a4f0ce08b612
lines: 1-29
supersedes: 01M88MFF9KQ65PH65HH9YP4SWG
---

Lem.Grants is folded by clients (Fable): it may reference only FSharp.Core, Lem.Contracts and Lem.Identity (a principal's kind, from its id), and use no BCL types beyond tests/Lem.Grants.Tests/ArchitectureTests.fs's allowlist. Avoid Array.* functions (they inline ArgumentNullException) and StringComparison/StartsWith(string) (culture); use the Text helpers in Pattern.fs.
