---
id: 01M894R5HTAP2F30WXAHNX6VE8
anchor: '@file'
created: 2026-11-25T10:41:46Z
norm: '1'
sig: 81590f63c7cc7524
body_hash: 670f56a448f6a2d9
raw_hash: 8a4afae267eedb3f
vouched: 2026-12-01T22:11:57Z
lines: 1-48
supersedes: 01M88W1ZHZX66K1YB4FY4N6HER
---

Lem.Sdk may reference only Lem.Prelude, Lem.Contracts, Lem.Contracts.TypeScript (interpreters generate declarations, T117), Lem.Effects, Lem.Variants, Lem.Models, Lem.Grants and Lem.Identity (identity providers, T122): built-in extensions see exactly what it references. tests/Lem.Extensions.Tests/ArchitectureTests.fs (sdkSurface and the SDK's project list), docs/modules/sdk.md and docs/modules/extensions.md must change with it, and each must be an SDK package (IsPackable).
