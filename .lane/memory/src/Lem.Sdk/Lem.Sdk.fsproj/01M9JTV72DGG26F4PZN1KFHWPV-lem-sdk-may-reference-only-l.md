---
id: 01M9JTV72DGG26F4PZN1KFHWPV
anchor: '@file'
created: 2026-12-11T15:16:46Z
norm: '1'
sig: 81590f63c7cc7524
body_hash: d981bad28b8a0363
raw_hash: 75a475b8a3da3801
lines: 1-61
supersedes: 01M894R5HTAP2F30WXAHNX6VE8
---

Lem.Sdk may reference only Lem.Prelude, Lem.Contracts, Lem.Contracts.TypeScript (interpreters generate declarations, T117), Lem.Effects, Lem.Variants, Lem.Models, Lem.Grants, Lem.Ledger (LedgerStore, T301b) and Lem.Identity (identity providers, T122): built-in extensions see exactly what it references. Not Lem.Machines: Lem.Ledger keeps its own LedgerRef so the machine types stay private. tests/Lem.Extensions.Tests/ArchitectureTests.fs (sdkSurface and the SDK's project list), docs/modules/sdk.md and docs/modules/extensions.md must change with it, and each must be an SDK package (IsPackable).
