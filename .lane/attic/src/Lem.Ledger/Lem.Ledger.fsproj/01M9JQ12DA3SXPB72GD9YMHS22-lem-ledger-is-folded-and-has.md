---
id: 01M9JQ12DA3SXPB72GD9YMHS22
anchor: '@file'
created: 2026-12-11T14:10:03Z
norm: '1'
---

Lem.Ledger is folded and hashed by Fable clients: reference only FSharp.Core, Lem.Machines and Lem.Contracts, and no BCL types beyond tests/Lem.Ledger.Tests/ArchitectureTests.fs. That rules out System.Security.Cryptography (use Sha256), String.Split (StringSplitOptions) and constant array literals (RuntimeHelpers.InitializeArray; use Array.ofList).
