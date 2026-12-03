---
id: 01M88W1ZHZX66K1YB4FY4N6HER
anchor: '@file'
created: 2026-11-25T08:09:50Z
norm: '1'
sig: 81590f63c7cc7524
body_hash: 6fa396d0f11ab81a
raw_hash: fcb7c5e3bf4e8131
vouched: 2026-11-25T10:26:12Z
lines: 1-48
supersedes: 01M88KH4BZA61XQP0QTBRFJSTB
---

Lem.Sdk may reference only Lem.Prelude, Lem.Contracts, Lem.Contracts.TypeScript (interpreters generate declarations, T117), Lem.Effects, Lem.Variants, Lem.Models and Lem.Grants: built-in extensions see exactly what it references. tests/Lem.Extensions.Tests/ArchitectureTests.fs (sdkSurface and the SDK's project list), docs/modules/sdk.md and docs/modules/extensions.md must change with it, and each must be an SDK package (IsPackable).
