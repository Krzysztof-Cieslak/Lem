---
id: 01M9JQDBQSE8S4EYDJ7XNMRC8M
anchor: '@file'
created: 2026-12-11T14:16:46Z
norm: '1'
sig: 81590f63c7cc7524
body_hash: dc0c9910a5d4e12d
raw_hash: c1ff11265da98790
lines: 1-26
---

Lem.Ledger is folded and hashed by Fable clients: reference only FSharp.Core, Lem.Machines, Lem.Contracts and Lem.Identity, and no BCL types beyond tests/Lem.Ledger.Tests/ArchitectureTests.fs. That rules out System.Security.Cryptography (use Sha256), String.Split (StringSplitOptions), culture-sensitive string APIs and constant array literals (RuntimeHelpers.InitializeArray; use Array.ofList).
