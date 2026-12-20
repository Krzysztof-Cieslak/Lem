---
id: 01M9JW5R5AVYKE5G06CMCXA2XX
anchor: '@file'
created: 2026-12-11T15:40:00Z
norm: '1'
sig: 81590f63c7cc7524
body_hash: 8d3ab1d289ac49f5
raw_hash: 685b59f4e2d6a812
vouched: 2026-12-20T01:58:59Z
lines: 1-30
supersedes: 01M9JQDBQSE8S4EYDJ7XNMRC8M
---

Lem.Ledger is folded and hashed by Fable clients and is part of the public SDK: reference only FSharp.Core, Lem.Contracts and Lem.Identity (not Lem.Machines, which must stay out of the SDK; the Machine record lives in Lem.Ledger.Host), and no BCL types beyond tests/Lem.Ledger.Tests/ArchitectureTests.fs. That rules out System.Security.Cryptography (use Sha256), String.Split (StringSplitOptions), culture-sensitive string APIs and constant array literals (RuntimeHelpers.InitializeArray; use Array.ofList).
